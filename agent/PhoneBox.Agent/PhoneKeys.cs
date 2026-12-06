using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

/// <summary>
/// One paired phone's own Wi-Fi key, as the agent keeps it: the SHA-256 of the key, never the key itself, so a copy of the
/// file (a backup, another account reading it) lets nobody in.
/// </summary>
public sealed class PhoneKey
{
    /// <summary>Made by the agent (16 hex characters): names the key in Settings and in DELETE /api/lan/phones/{id}.</summary>
    public string Id { get; set; } = "";
    /// <summary>SHA-256 of the key, lowercase hex.</summary>
    public string Hash { get; set; } = "";
    /// <summary>
    /// The device id the phone gave when it was paired (X-PhoneBox-Device). Everything that looks at a device id (its
    /// pages, its widgets' permissions, the phone list) takes this one, so a request cannot pass for another phone by
    /// naming another id. Every key handed out now has one; a record without one (a hand-edited file) takes the id of
    /// its first request and keeps it. It is never made up: the phone's pages and name are kept under its own id.
    /// </summary>
    public string? Device { get; set; }
    public string? Model { get; set; }
    /// <summary>How the key was handed over: "usb", "code" (the QR code) or "upgrade" (from the old shared key).</summary>
    public string? Via { get; set; }
    public long Created { get; set; }
    /// <summary>The last request with this key (ms); null until the phone first uses it.</summary>
    public long? LastSeen { get; set; }

    [JsonIgnore] internal byte[] HashBytes { get; set; } = [];

    internal PhoneKey Copy() => (PhoneKey)MemberwiseClone();
}

/// <summary>
/// The phones' Wi-Fi keys (S6). Every phone gets a key of its own when it pairs (over USB, with the QR code, or by trading
/// the old shared key once), so one lost or sold phone can be cut off without unpairing the others. Kept in
/// <c>phones.json</c> next to the config (owner-only), not in config.json: the settings page saves config.json whole,
/// and a tab opened before a revoke would otherwise bring a revoked key back with its next save; and a phone's "last
/// seen" would otherwise change the settings' version, which makes every phone reload its config.
/// </summary>
public sealed class PhoneKeys
{
    public const string FileName = "phones.json";
    /// <summary>More than any household needs; it keeps the file from growing without end.</summary>
    public const int MaxPhones = 64;
    /// <summary>
    /// Keys traded for the shared key: whoever holds a copy of the shared key can trade it too, while it is accepted, so
    /// these get a share of <see cref="MaxPhones"/> of their own and never take the slots pairing over USB or by QR code needs.
    /// </summary>
    public const int MaxUpgradeKeys = 16;
    /// <summary>"Last seen" is written to disk at most this often per phone (and the first time); it is kept in memory always.</summary>
    internal const long SeenWriteEveryMs = 10 * 60_000;
    /// <summary>A write of phones.json that failed is tried again after this long, on the next use of the keys.</summary>
    internal const long SaveRetryMs = 30_000;

    /// <summary>Sent by an app that keeps a key of its own per computer ("2"); an older app sends nothing.</summary>
    public const string PairingHeader = "X-PhoneBox-Pairing";
    /// <summary>On GET /api/pair over USB: the Wi-Fi key the app already holds for this computer, so it is kept, not replaced.</summary>
    public const string HeldKeyHeader = "X-PhoneBox-Wifi-Key";

    internal const string PhoneItem = "PhoneBox.Phone";
    internal const string SharedKeyItem = "PhoneBox.SharedKey";

    internal const string TooMany = "Too many paired phones: revoke one in Settings › Wi-Fi & Tailscale first";
    internal const string UpdateApp = "Update the PhoneBox app: this computer gives each phone a key of its own";
    internal const string IosNeedsSharedKey =
        "The iOS app pairs with the old shared key: turn on Accept the old shared key in Settings › Wi-Fi & Tailscale";
    internal const string NotSaved = "The key is revoked until PhoneBox restarts, but phones.json could not be saved";

    /// <summary>Which earlier keys of the same device a new key replaces.</summary>
    public enum Replace
    {
        None,
        /// <summary>Only keys never used and handed over the same way: an answer that was lost on the way, asked for again.</summary>
        Unused,
        /// <summary>Every key of the device: over USB the app proves itself with its USB key, so it is that phone.</summary>
        All,
    }

    public enum Revoked { NotFound, Done, NotSaved }

    public enum UpgradeRefusal { None, NoDevice, InUse, TooMany }

    private sealed class Stored
    {
        public List<PhoneKey> Phones { get; set; } = [];
        public long? SharedKeyLastUsed { get; set; }
        public string? SharedKeyModel { get; set; }
    }

    private readonly string? _path;
    private readonly Func<long> _now;
    private readonly Lock _lock = new();
    private readonly List<PhoneKey> _phones = [];
    private readonly Dictionary<string, CancellationTokenSource> _ends = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _seenWritten = new(StringComparer.Ordinal);
    private CancellationTokenSource _sharedEnd = new();
    private long? _sharedLastUsed;
    private string? _sharedModel;
    private long _sharedWritten;
    private (string? Token, bool Accept)? _shared;
    private bool _unsaved;
    private long _lastSaveTry;

    /// <param name="configDir">Where phones.json lives; null keeps the keys in memory only (tests).</param>
    public PhoneKeys(string? configDir = null, Func<long>? nowMs = null)
    {
        _now = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (configDir is null) return;
        _path = Path.Combine(configDir, FileName);
        Load();
    }

    public string? FilePath => _path;

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        AppPaths.RestrictToOwner(_path);
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(_path), ConfigStore.ReadOpts) ?? new();
            foreach (var p in stored.Phones ?? [])
            {
                if (p is null || !IsId(p.Id) || p.Hash is not { Length: 64 } || !p.Hash.All(char.IsAsciiHexDigitLower)) continue;
                if (_phones.Any(x => x.Id == p.Id)) continue;
                p.HashBytes = Convert.FromHexString(p.Hash);
                p.Device = CleanDevice(p.Device);
                p.Model = CleanModel(p.Model);
                _phones.Add(p);
            }
            _sharedLastUsed = stored.SharedKeyLastUsed;
            _sharedModel = CleanModel(stored.SharedKeyModel);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or FormatException)
        {
            // Unreadable: keep it aside for a look and start empty. Phones pair again (over USB on their own; with the old
            // shared key, if it is still accepted, by trading it again), which is safer than guessing at a damaged file.
            Console.Error.WriteLine($"could not read the phone keys ({_path}): {ex.Message}");
            try { File.Move(_path, _path + ".bad", overwrite: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Under _lock: writes the list beside the file, then moves it over (a reader never sees half a list). False when it
    /// could not: the change holds in memory, <see cref="Unsaved"/> says so, and the write is tried again on a later use.
    /// A revoke that was not written would come back with the next start, so callers report it.
    /// </summary>
    private bool SaveLocked()
    {
        if (_path is null) return true;
        _lastSaveTry = _now();
        try
        {
            var text = JsonSerializer.Serialize(new Stored { Phones = _phones, SharedKeyLastUsed = _sharedLastUsed, SharedKeyModel = _sharedModel },
                ConfigStore.WriteOpts);
            var tmp = _path + ".tmp";
            AppPaths.WriteAllTextPrivate(tmp, text);
            File.Move(tmp, _path, overwrite: true);
            _unsaved = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"could not save the phone keys ({_path}): {ex.Message}");
            _unsaved = true;
            return false;
        }
    }

    // under _lock: a write that failed earlier is tried again, now and then
    private void RetryLocked()
    {
        if (_unsaved && _now() - _lastSaveTry >= SaveRetryMs) SaveLocked();
    }

    /// <summary>True while a change (a revoke above all) holds in memory only, because phones.json could not be written.</summary>
    public bool Unsaved { get { lock (_lock) { RetryLocked(); return _unsaved; } } }

    // ---------------------------------------------------------------- keys

    internal static string NewKey() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string HashOf(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    private static bool IsId(string? id) => id is { Length: 16 } && id.All(char.IsAsciiHexDigitLower);

    /// <summary>A device id as PhoneRegistry takes it (1-32 ASCII letters and digits), or null.</summary>
    internal static string? CleanDevice(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 32 && id.All(char.IsAsciiLetterOrDigit) ? id : null;

    internal static string? CleanModel(string? model) =>
        new string((model ?? "").Where(c => c >= ' ' && c <= '~').Take(40).ToArray()).Trim() is { Length: > 0 } m ? m : null;

    public bool Full { get { lock (_lock) return _phones.Count >= MaxPhones; } }

    /// <summary>
    /// A new key for the phone with device id <paramref name="device"/> (a valid one: see <see cref="CleanDevice"/>): the
    /// key goes to the phone once, only its hash is kept. Null when <see cref="MaxPhones"/> keys exist already (after
    /// <paramref name="replace"/> made room).
    /// </summary>
    public (string Key, PhoneKey Phone)? Issue(string device, string? model, string via, Replace replace)
    {
        var clean = CleanDevice(device) ?? throw new ArgumentException("a key is only for a phone with a device id", nameof(device));
        lock (_lock) return IssueLocked(clean, model, via, replace);
    }

    // under _lock
    private (string Key, PhoneKey Phone)? IssueLocked(string device, string? model, string via, Replace replace)
    {
        if (replace != Replace.None)
            foreach (var old in _phones.Where(p => p.Device == device && (replace == Replace.All || (p.LastSeen is null && p.Via == via))).ToList())
                RemoveLocked(old);
        if (_phones.Count >= MaxPhones) return null;
        var key = NewKey();
        var hash = HashOf(key);
        string id;
        do id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        while (_phones.Any(p => p.Id == id));
        var phone = new PhoneKey
        {
            Id = id, Hash = hash, HashBytes = Convert.FromHexString(hash), Device = device, Model = CleanModel(model), Via = via,
            Created = _now(),
        };
        _phones.Add(phone);
        SaveLocked(); // a key not written down is lost with a restart; the phone then pairs again, nothing is let in
        return (key, phone.Copy());
    }

    /// <summary>
    /// A key traded for the shared key (POST /api/pair/upgrade). Whoever holds a copy of the shared key can ask, under any
    /// device id, so: a device id is required; a device that already uses a key of its own gets no other; an earlier
    /// traded key of the device never used (an answer lost on the way) is replaced, so a device has at most one; and traded
    /// keys have their own limit (<see cref="MaxUpgradeKeys"/>), below the one for all phones.
    /// </summary>
    public ((string Key, PhoneKey Phone)? Issued, UpgradeRefusal Refusal) Upgrade(string? device, string? model)
    {
        if (CleanDevice(device) is not { } clean) return (null, UpgradeRefusal.NoDevice);
        lock (_lock)
        {
            if (_phones.Any(p => p.Device == clean && p.LastSeen is not null)) return (null, UpgradeRefusal.InUse);
            foreach (var old in _phones.Where(p => p.Device == clean && p.Via == "upgrade").ToList()) RemoveLocked(old);
            if (_phones.Count(p => p.Via == "upgrade") >= MaxUpgradeKeys) return (null, UpgradeRefusal.TooMany);
            return IssueLocked(clean, model, "upgrade", Replace.None) is { } issued ? (issued, UpgradeRefusal.None) : (null, UpgradeRefusal.TooMany);
        }
    }

    /// <summary>The phone whose key is in <c>Authorization: Bearer</c>, or null.</summary>
    public PhoneKey? Find(string? authorization) =>
        authorization is not null && authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? FindKey(authorization[7..]) : null;

    /// <summary>
    /// The phone holding <paramref name="key"/>, or null. The key is hashed first and every stored hash is compared in fixed
    /// time, so neither the time taken nor which record matched says anything about a key.
    /// </summary>
    public PhoneKey? FindKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 256) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        lock (_lock)
        {
            PhoneKey? found = null;
            foreach (var p in _phones)
                if (CryptographicOperations.FixedTimeEquals(p.HashBytes, hash)) found = p;
            return found?.Copy();
        }
    }

    /// <summary>The paired phones, oldest first (copies).</summary>
    public IReadOnlyList<PhoneKey> All()
    {
        lock (_lock)
        {
            RetryLocked(); // Settings asks every few seconds: a write that failed is tried again meanwhile
            return _phones.Select(p => p.Copy()).ToList();
        }
    }

    /// <summary>
    /// Removes a phone's key: its next request is refused, and what it has open now is ended. <see cref="Revoked.NotSaved"/>:
    /// revoked now, but phones.json could not be written, so a restart before a later write succeeds would bring it back.
    /// </summary>
    public Revoked Revoke(string id)
    {
        lock (_lock)
        {
            if (_phones.FirstOrDefault(p => p.Id == id) is not { } phone) return Revoked.NotFound;
            RemoveLocked(phone);
            return SaveLocked() ? Revoked.Done : Revoked.NotSaved;
        }
    }

    /// <summary>Removes every phone's key (a new shared key, "unpair phones"); returns how many there were.</summary>
    public int RevokeAll()
    {
        lock (_lock)
        {
            var n = _phones.Count;
            foreach (var p in _phones.ToList()) RemoveLocked(p);
            if (n > 0) SaveLocked();
            return n;
        }
    }

    // under _lock: the key goes, and whatever the phone has open with it is ended
    private void RemoveLocked(PhoneKey phone)
    {
        _phones.RemoveAll(p => p.Id == phone.Id);
        _seenWritten.Remove(phone.Id);
        if (_ends.Remove(phone.Id, out var end)) { end.Cancel(); end.Dispose(); }
    }

    /// <summary>
    /// A request with this phone's key: remembered in memory, written down now and then (see <see cref="SeenWriteEveryMs"/>).
    /// Returns the device id the request is for: the record's, or, for a record without one, the id this request names
    /// (<paramref name="requestDevice"/>, kept from then on); null when neither has one.
    /// </summary>
    public string? Seen(PhoneKey phone, string? requestDevice = null)
    {
        var now = _now();
        lock (_lock)
        {
            if (_phones.FirstOrDefault(p => p.Id == phone.Id) is not { } stored) return phone.Device;
            var write = stored.LastSeen is null;
            stored.LastSeen = now;
            if (stored.Device is null && CleanDevice(requestDevice) is { } bound)
            {
                stored.Device = bound;
                write = true;
            }
            if (write || !_seenWritten.TryGetValue(stored.Id, out var written) || now - written >= SeenWriteEveryMs)
            {
                _seenWritten[stored.Id] = now;
                SaveLocked();
            }
            else RetryLocked();
            return stored.Device;
        }
    }

    /// <summary>
    /// A token cancelled when this phone's key is revoked (already cancelled when it is gone): the request gate ends the
    /// phone's open streams and WebSockets with it.
    /// </summary>
    public CancellationToken EndOf(PhoneKey phone)
    {
        lock (_lock)
        {
            if (_phones.All(p => p.Id != phone.Id)) return new CancellationToken(true);
            if (!_ends.TryGetValue(phone.Id, out var end)) _ends[phone.Id] = end = new CancellationTokenSource();
            return end.Token;
        }
    }

    // ---------------------------------------------------------------- the old shared key

    /// <summary>When the old shared key was last used (ms), and by which model: Settings shows it before it is turned off.</summary>
    public (long? At, string? Model) SharedKeyLastUsed { get { lock (_lock) return (_sharedLastUsed, _sharedModel); } }

    /// <summary>A request with the old shared key.</summary>
    public void SharedKeySeen(string? model)
    {
        var now = _now();
        lock (_lock)
        {
            _sharedLastUsed = now;
            _sharedModel = CleanModel(model) ?? _sharedModel;
            if (now - _sharedWritten >= SeenWriteEveryMs)
            {
                _sharedWritten = now;
                SaveLocked();
            }
        }
    }

    /// <summary>A token cancelled when the shared key stops working (turned off, or replaced by a new one).</summary>
    public CancellationToken SharedKeyEnd { get { lock (_lock) return _sharedEnd.Token; } }

    /// <summary>
    /// Follows the Wi-Fi settings, at start and after each save. A new shared key ("New key (unpair phones)") unpairs every
    /// phone, its own keys included, as the button says. Turning "Accept the old shared key" off ends what phones have open
    /// with it, and revokes the keys traded for it that were never used (whoever held a copy of the shared key could have
    /// traded it under any name); traded keys in use stay, Settings lists them with how they were made. The first call
    /// only takes note.
    /// </summary>
    public void SettingsSaved(LanConfig lan)
    {
        lock (_lock)
        {
            if (_shared is { } before)
            {
                var newKey = !string.Equals(before.Token, lan.Token, StringComparison.Ordinal);
                var turnedOff = before.Accept && !lan.AcceptSharedKey;
                if (newKey)
                {
                    foreach (var p in _phones.ToList()) RemoveLocked(p);
                    SaveLocked();
                }
                else if (turnedOff)
                {
                    var unused = _phones.Where(p => p.Via == "upgrade" && p.LastSeen is null).ToList();
                    foreach (var p in unused) RemoveLocked(p);
                    if (unused.Count > 0) SaveLocked();
                }
                if (newKey || turnedOff)
                {
                    _sharedEnd.Cancel();
                    _sharedEnd.Dispose();
                    _sharedEnd = new CancellationTokenSource();
                }
            }
            _shared = (lan.Token, lan.AcceptSharedKey);
        }
    }

    // ---------------------------------------------------------------- pairing answers

    /// <summary>
    /// What a pairing request gets: a key of its own only from an app that keeps one per computer
    /// (<see cref="PairingHeader"/> "2") and names its device, so the key is bound to the id its pages, widget rights and
    /// name are kept under. An older app (which may name no device on a claim) or the iOS app gets the shared key while
    /// that is accepted; otherwise it is refused with what to do.
    /// </summary>
    internal static (bool Own, string? Refusal) PairingRule(LanConfig lan, IHeaderDictionary headers)
    {
        if (headers[PairingHeader].ToString() == "2" && CleanDevice(headers["X-PhoneBox-Device"].ToString()) is not null) return (true, null);
        if (lan.AcceptSharedKey && !string.IsNullOrEmpty(lan.Token)) return (false, null);
        return (false, RequestGate.IsIosApp(headers) ? IosNeedsSharedKey : UpdateApp);
    }

    /// <summary>
    /// The Wi-Fi key GET /api/pair (USB) hands out, and its kind ("phone" or "shared"); null with the reason when none.
    /// The app asks about once a minute while plugged in, so an app that already holds a key of its own for this computer
    /// (<see cref="HeldKeyHeader"/>) keeps it. An app from before per-phone keys would store whatever comes, and would get
    /// a new key every minute, so it gets the shared key while that is accepted (see <see cref="PairingRule"/>).
    /// </summary>
    public (string? Token, string? Kind, string? Error) ForUsbPairing(LanConfig lan, IHeaderDictionary headers)
    {
        var (own, refusal) = PairingRule(lan, headers);
        if (!own) return refusal is null ? (lan.Token, "shared", null) : (null, null, refusal);
        var held = headers[HeldKeyHeader].ToString();
        if (FindKey(held) is not null) return (held, "phone", null);
        // no key of its own yet (the shared one, a revoked one, none): over USB the app has proved itself with its USB key
        return Issue(headers["X-PhoneBox-Device"].ToString(), headers["X-PhoneBox-Model"].ToString(), "usb", Replace.All) is { } issued
            ? (issued.Key, "phone", null)
            : (null, null, TooMany);
    }

    // ---------------------------------------------------------------- the request

    /// <summary>The phone whose own key let this Wi-Fi request in, or null (the shared key, USB, this computer).</summary>
    public static PhoneKey? Of(HttpContext ctx) => ctx.Items[PhoneItem] as PhoneKey;

    /// <summary>True when the request came over Wi-Fi with the old shared key.</summary>
    public static bool CameWithSharedKey(HttpContext ctx) => ctx.Items.ContainsKey(SharedKeyItem);
}
