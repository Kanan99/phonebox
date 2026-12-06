using System.Security.Cryptography;
using System.Text;
using QRCoder;

namespace PhoneBox.Agent;

/// <summary>
/// Pairing a phone over Wi-Fi without USB. The settings page asks for a one-time code and shows a QR code with a
/// pairing link: the computer's name, addresses, Wi-Fi port, the TLS certificate fingerprint and the code. The phone
/// opens the link, pins the certificate from the fingerprint, and trades the code for the Wi-Fi key over TLS
/// (<c>POST /api/pair/claim</c>). The key itself is never in the QR code; a code works once, for a few minutes.
/// </summary>
public sealed class PairingCodes
{
    public const long LifetimeMs = 5 * 60_000;

    // A wrong code does not end the pairing. Earlier builds dropped the code after 10 wrong ones, which let anyone on the
    // Wi-Fi (the claim needs no key) stop every pairing with 10 requests. The code is not guessable anyway: 128 random
    // bits, five minutes, one use, compared in fixed time; guessing is slowed down per address (PairingClaimLimiter).
    private readonly Lock _lock = new();
    private byte[]? _code;
    private long _expiresAt;
    private long _claims;
    private long _attempt; // numbers each Start, so a late cancel from an old dialog cannot end a newer pairing

    /// <summary>How many phones have paired with a code since the agent started (the settings page watches it).</summary>
    public long Claims => Interlocked.Read(ref _claims);

    /// <summary>Starts a new pairing; the previous code stops working.</summary>
    public (string Code, long ExpiresAt, long Attempt) Start(long nowMs)
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        var code = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        lock (_lock)
        {
            _code = Encoding.UTF8.GetBytes(code);
            _expiresAt = nowMs + LifetimeMs;
            return (code, _expiresAt, ++_attempt);
        }
    }

    /// <summary>Ends a pairing when its dialog closes; a newer pairing (another attempt) is left alone.</summary>
    public void Cancel(long attempt) { lock (_lock) if (attempt == _attempt) _code = null; }

    /// <summary>
    /// True once for the current, unexpired code; a used, expired or wrong code returns false. A wrong code leaves the
    /// current one working (see the note on the fields).
    /// </summary>
    public bool Claim(string? code, long nowMs)
    {
        lock (_lock)
        {
            if (_code is null || string.IsNullOrEmpty(code)) return false;
            if (nowMs > _expiresAt) { _code = null; return false; }
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code), _code)) return false;
            _code = null; // one phone per code
            Interlocked.Increment(ref _claims);
            return true;
        }
    }

    /// <summary>
    /// The code from a <c>POST /api/pair/claim</c> body, or null for anything else. Anyone on the Wi-Fi can send this
    /// request without the key, so every bad body (wrong or missing Content-Type, unknown charset, malformed or
    /// oversized JSON) must end as a plain refusal, not as an unhandled exception that is logged to agent.log.
    /// </summary>
    internal static async Task<string?> ReadClaimCodeAsync(HttpRequest req)
    {
        string? code = null;
        // the body limit (1 KB, set by the middleware for keyless requests) also stops chunked uploads without a length
        try { code = (await req.ReadFromJsonAsync<PairClaim>())?.Code; }
        catch (Exception e) when (e is System.Text.Json.JsonException or BadHttpRequestException or IOException
            or InvalidOperationException) { } // InvalidOperationException: not JSON, or a charset .NET does not know
        return code is { Length: > 0 and <= 64 } ? code : null;
    }

    /// <summary>
    /// The link in the QR code. Everything is in the fragment (after <c>#</c>), which browsers never send to a server,
    /// so opening the link in a browser instead of the app does not leak the code to the web page's host.
    /// </summary>
    public static string Link(string pc, string fingerprint, int port, IEnumerable<string> hosts, string code) =>
        "https://ersinkoc.github.io/phonebox/pair/#v=1"
        + "&pc=" + Uri.EscapeDataString(pc)
        + "&fp=" + fingerprint
        + "&port=" + port
        + "&h=" + string.Join(",", hosts.Select(Uri.EscapeDataString))
        + "&c=" + code;

    /// <summary>
    /// The start of the certificate fingerprint ("AB12 CD34"): the settings page shows it next to the QR code and the
    /// phone shows it in its confirmation, so a pairing link from anyone else is easy to spot.
    /// </summary>
    public static string Check(string fingerprint) =>
        fingerprint.Length < 8 ? fingerprint.ToUpperInvariant() : $"{fingerprint[..4]} {fingerprint[4..8]}".ToUpperInvariant();

    /// <summary>A QR code as SVG markup (shown through an &lt;img&gt;, so it cannot run anything).</summary>
    public static string Svg(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(data).GetGraphic(8, "#000000", "#ffffff", drawQuietZones: true);
    }
}

/// <summary>
/// At most <see cref="PerMinute"/> pairing claims a minute from one address: the claim needs no key, so anyone on the
/// Wi-Fi can send it, and this keeps a flood of guesses from costing the agent more than a 429. It is not what protects
/// the code (128 random bits do), so it counts per whole address, never per network: an IPv6 /64 or a NAT shared with the
/// phone would let a neighbour use up the phone's allowance and block the pairing again. Memory is bounded: at most
/// <see cref="MaxAddresses"/> addresses are tracked, and when that is full the quietest one is forgotten (it can then
/// claim a little sooner, which costs nothing, while the phone's own address is never blocked by anyone else's).
/// </summary>
public sealed class PairingClaimLimiter(Func<long>? nowMs = null)
{
    public const int PerMinute = 5;
    public const long WindowMs = 60_000;
    public const int MaxAddresses = 1024;

    private readonly Func<long> _now = nowMs ?? (() => Environment.TickCount64);
    private readonly Lock _lock = new();
    // address -> the times of its claims let through in the last minute (at most PerMinute)
    private readonly Dictionary<string, Queue<long>> _recent = new(StringComparer.Ordinal);

    /// <summary>How many addresses are tracked now (tests check the bound).</summary>
    internal int Tracked { get { lock (_lock) return _recent.Count; } }

    /// <summary>True when a claim from <paramref name="address"/> may go on (and counts it); false: answer 429.</summary>
    public bool Allow(System.Net.IPAddress? address)
    {
        // an IPv4 phone may arrive as ::ffff:a.b.c.d on a dual-stack socket: one address, one allowance
        var key = address is null ? "" : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        var now = _now();
        lock (_lock)
        {
            if (!_recent.TryGetValue(key, out var times))
            {
                if (_recent.Count >= MaxAddresses) MakeRoom(now);
                _recent[key] = times = new Queue<long>(PerMinute);
            }
            while (times.Count > 0 && now - times.Peek() >= WindowMs) times.Dequeue();
            // a refused claim is not counted: an address that keeps hammering gets in again a minute after its last
            // accepted claim, not never
            if (times.Count >= PerMinute) return false;
            times.Enqueue(now);
            return true;
        }
    }

    // full: drop the addresses whose claims are all older than a minute; if none, the one that claimed longest ago
    private void MakeRoom(long now)
    {
        foreach (var (key, times) in _recent.ToList())
            if (times.Count == 0 || now - times.Last() >= WindowMs) _recent.Remove(key);
        if (_recent.Count < MaxAddresses) return;
        var quietest = _recent.MinBy(x => x.Value.Count == 0 ? long.MinValue : x.Value.Last()).Key;
        _recent.Remove(quietest);
    }
}
