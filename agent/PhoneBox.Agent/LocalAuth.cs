using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// The local port's key. Only programs on this computer reach 127.0.0.1, but on a computer with more than one user (or a
/// sandboxed app, a container on the host network) that is not only the user's own: without a key any of them could read
/// the settings' secrets, rewrite them, run shortcut commands and answer coding-agent prompts. So every request on the
/// local port carries the key, apart from a few that hold nothing (the settings page's HTML, the panel's files, a
/// "the agent is up" check, the Spotify sign-in's return), and the webhook endpoints also take the webhook key, for sending
/// only (<see cref="Lan.IsWebhookSend"/>).
/// <list type="bullet">
/// <item>The key is 32 random bytes in <c>local-key</c> next to the config file in use (owner-only), so a <c>--config</c>
/// test instance has its own. <c>local-auth.header</c> beside it holds the same key as a header line, for
/// <c>curl -H @file</c>: the coding-agent hooks send it that way, and read the file when they run, but only to an agent
/// they know is this one (<see cref="HookTransport"/>), never to whatever answers on the port.</item>
/// <item>A browser signs in once: a login link (<c>/?k=…</c>, signed with the key, ten minutes, once) or the key typed into
/// the page starts a session. Its token is handed to the page's script in the login answer (a link's redirect carries only
/// a one-time <c>#c=</c> code the page trades for it), which keeps it in the origin's own storage and sends it as
/// <see cref="SessionHeader"/>, once the agent proved it is this PhoneBox (<see cref="HelloPath"/>). Not a cookie: a browser sends a
/// cookie for 127.0.0.1 to every port there, so any other user's server on the loopback that the browser visits would
/// get it. The agent keeps only the sessions' hashes, in memory: every start ends them all, as does "Sign out all browsers".
/// A program that takes the port while PhoneBox is down serves pages on the same origin and can read that storage, so a
/// token must not outlive the agent that made it.</item>
/// <item>Images (an &lt;img&gt;, a CSS background) cannot send a header: a second cookie, made from the session, opens only
/// GETs of <see cref="ImagePaths"/>. A leak of it shows those pictures, nothing else, and it ends with its session.</item>
/// <item>A login link never goes on a command line, where another user of the computer could read it (/proc): on Windows
/// and macOS the tray and menu bar icons and a second start of PhoneBox write it into an owner-only page in the config
/// folder and open that file. On Linux the browser is often a snap that cannot read that hidden folder: the plain page
/// opens, and the link is printed on the terminal.</item>
/// </list>
/// The key, login codes and sessions are never logged.
/// </summary>
public sealed class LocalAuth
{
    public const string Header = "X-PhoneBox-Local";
    public const string KeyFileName = "local-key";
    public const string HeaderFileName = "local-auth.header";
    /// <summary>Where earlier builds kept sessions across starts; removed at start (sessions now end with the agent).</summary>
    internal const string SessionsFileName = "local-sessions.json";
    public const string LoginPath = "/api/local/login";
    public const string LogoutAllPath = "/api/local/logout-all";
    public const string ImageCookiePath = "/api/local/img-cookie";
    /// <summary>
    /// Open: the agent proves it is this PhoneBox before a page sends its session token, or before a sign-in link or the
    /// typed key goes to whatever listens on the port (another user's program could, while PhoneBox is down). See
    /// <see cref="HelloAsync"/>.
    /// </summary>
    public const string HelloPath = "/api/local/hello";
    /// <summary>ctx.Items: when the request was let in with a session, the token that is cancelled when that session ends.</summary>
    internal const string SessionEndItem = "PhoneBox.LocalSessionEnd";
    internal static readonly TimeSpan ExchangeLifetime = TimeSpan.FromSeconds(30);
    /// <summary>The header a signed-in page sends its session token in.</summary>
    public const string SessionHeader = "X-PhoneBox-Local-Session";
    /// <summary>
    /// The only paths the image cookie opens, and only for GET: the pictures the panel shows with &lt;img src&gt; or a CSS
    /// url() (the rest it fetches with the header). Compared whole, after /agent/api became /api.
    /// </summary>
    internal static readonly string[] ImagePaths =
        ["/api/shortcuts/icon", "/api/wallpaper", "/api/art", "/api/controls/radio-logo", "/api/discord/img", "/api/apps/icon", "/api/steam/cover"];
    internal const string GuestItem = "PhoneBox.LocalGuest";
    /// <summary>ctx.Items: let in with the webhook key rather than the local key (see <see cref="CameWithWebhookKey"/>).</summary>
    internal const string WebhookItem = "PhoneBox.LocalWebhook";
    internal static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    internal const int LoginsPerMinute = 10;
    /// <summary>Signed-in browsers kept at once; a new one beyond that ends the one used longest ago.</summary>
    internal const int MaxSessions = 20;
    internal static readonly TimeSpan SessionIdle = TimeSpan.FromDays(365);
    // the page that opens a login link: written for the browser, gone a couple of minutes later
    private const string OpenFilePrefix = "open-settings-";
    internal static readonly TimeSpan OpenFileLifetime = TimeSpan.FromMinutes(2);

    /// <summary>What the local key check made of a request (see <see cref="AdmitAsync"/>).</summary>
    internal enum Admission
    {
        /// <summary>Answered here: a refusal, a login, a sign-out.</summary>
        Answered,
        /// <summary>It carried the local key or a session.</summary>
        Keyed,
        /// <summary>Let through without either: an open path, a webhook with the webhook key, a picture with the image
        /// cookie.</summary>
        Open,
    }

    /// <summary>
    /// The header file the hooks installed from this agent read (null: none, as in tests that do not ask for one). Set
    /// once at start; the hooks' public Install paths use it.
    /// </summary>
    internal static string? HookHeaderFile { get; set; }

    private readonly byte[] _key;
    private readonly Func<DateTimeOffset> _now;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, long> _usedCodes = new(StringComparer.Ordinal); // signature -> expires (unix s)
    private readonly Queue<long> _failedLogins = new();                                   // wrong keys typed (unix ms)
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal); // SHA-256 of the token -> times
    // per session, cancelled when it ends: connections it opened (the trackpad's WebSocket, the live stream) end with it
    private readonly Dictionary<string, CancellationTokenSource> _sessionEnds = new(StringComparer.Ordinal);
    // the one-time codes a login link hands the page (#c=), SHA-256 -> expiry (unix ms): the token itself never goes in a URL
    private readonly Dictionary<string, long> _exchange = new(StringComparer.Ordinal);

    private sealed class Session
    {
        public long Created;
        public long LastUsed;
    }

    public int Port { get; }
    // removes the pages written to open a login link, once the browser has read them
    private Timer Cleanup { get; }
    public string KeyFile { get; }
    public string HeaderFile { get; }
    /// <summary>
    /// Cookies are per host, not per port: an instance on another port (a test one, with its own key) gets a name of its
    /// own, so signing in there does not sign the browser out of the usual one.
    /// </summary>
    public string ImageCookieName => Port == 8765 ? "pb_img" : $"pb_img_{Port}";

    private LocalAuth(string keyFile, string headerFile, string key, int port, Func<DateTimeOffset>? now)
    {
        KeyFile = keyFile;
        HeaderFile = headerFile;
        Port = port;
        _key = Encoding.UTF8.GetBytes(key);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        var dir = Path.GetDirectoryName(keyFile)!;
        // sessions live in memory only, so a start ends every one; a file an earlier build left is no use to anyone
        try { File.Delete(Path.Combine(dir, SessionsFileName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        CleanOpenFiles(dir);
        Cleanup = new Timer(_ => CleanOpenFiles(dir), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// The key of the config folder <paramref name="dir"/>, made on first use (and again when the file is damaged), with
    /// its header file written to match.
    /// </summary>
    public static LocalAuth Load(string dir, int port, Func<DateTimeOffset>? now = null)
    {
        Directory.CreateDirectory(dir);
        var keyFile = Path.Combine(dir, KeyFileName);
        var key = ReadKey(keyFile);
        if (key is null)
        {
            key = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            WritePrivate(keyFile, key + "\n");
        }
        else AppPaths.RestrictToOwner(keyFile);
        var headerFile = Path.Combine(dir, HeaderFileName);
        var line = $"{Header}: {key}\n";
        string? current = null;
        try { current = File.ReadAllText(headerFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (current != line) WritePrivate(headerFile, line);
        else AppPaths.RestrictToOwner(headerFile);
        return new LocalAuth(keyFile, headerFile, key, port, now);
    }

    /// <summary>The key in a key file, or null when there is none (or it is not one PhoneBox wrote).</summary>
    internal static string? ReadKey(string keyFile)
    {
        try
        {
            var text = File.ReadAllText(keyFile).Trim();
            return Regex.IsMatch(text, "^[A-Za-z0-9_-]{32,128}$") ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // beside the file, then moved over it: a reader never sees a half-written key
    private static void WritePrivate(string path, string text)
    {
        var tmp = path + ".tmp";
        AppPaths.WriteAllTextPrivate(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>The config folder a start with these arguments uses (the folder of <c>--config</c>, or the usual one).</summary>
    public static string ConfigDirOf(string[] args) =>
        Path.GetDirectoryName(Path.GetFullPath(args.SkipWhile(a => a != "--config").Skip(1).FirstOrDefault() ?? AppPaths.ConfigPath))
        ?? AppPaths.ConfigDir;

    private static string Sign(byte[] key, string text) => Base64Url.EncodeToString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)));

    /// <summary>A one-time login code made at <paramref name="at"/>: anyone who can read the key file can make one.</summary>
    internal static string LoginCode(string key, DateTimeOffset at)
    {
        var seconds = at.ToUnixTimeSeconds();
        return $"{seconds}.{Sign(Encoding.UTF8.GetBytes(key), "login:" + seconds)}";
    }

    /// <summary>A link that signs the browser in and opens the settings page.</summary>
    internal static string LoginUrl(string key, int port, DateTimeOffset at) => $"http://127.0.0.1:{port}/?k={LoginCode(key, at)}";

    /// <summary>A fresh login link to this agent's settings page (never log it, never pass it to another program).</summary>
    public string LoginUrl() => $"http://127.0.0.1:{Port}/?k={LoginCode(Encoding.UTF8.GetString(_key), _now())}";

    // ---------------------------------------------------------------- opening the settings without a code on a command line

    /// <summary>
    /// Writes an owner-only page into <paramref name="dir"/> that sends the browser on to <paramref name="url"/>, and
    /// returns its path. Opening the file puts only its path on the browser's command line, which any user can read; the
    /// link stays in a file only this user can.
    /// </summary>
    internal static string WriteOpenFile(string dir, string url)
    {
        var path = Path.Combine(dir, OpenFilePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)) + ".html");
        var js = JsonSerializer.Serialize(url);
        var html = System.Net.WebUtility.HtmlEncode(url);
        AppPaths.WriteAllTextPrivate(path,
            "<!doctype html><meta charset=\"utf-8\"><meta name=\"referrer\" content=\"no-referrer\"><title>PhoneBox</title>\n" +
            $"<script>location.replace({js});</script>\n<p><a href=\"{html}\">Open the PhoneBox settings</a></p>\n");
        return path;
    }

    // the pages written for the browser, once it has had time to read them (also those another process left behind)
    private static void CleanOpenFiles(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, OpenFilePrefix + "*.html"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > OpenFileLifetime) File.Delete(f);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
    }

    /// <summary>
    /// Opens the settings page of the agent on <paramref name="port"/> in the browser, signed in with the key of
    /// <paramref name="configDir"/> (a second start of PhoneBox, <c>--open-settings</c>), through a page in that folder.
    /// On a terminal the link is printed too, for a computer without a desktop (an SSH session).
    /// </summary>
    public static void OpenSettings(int port, string configDir)
    {
        var key = ReadKey(Path.Combine(configDir, KeyFileName));
        if (key is null) { Open($"http://127.0.0.1:{port}/"); return; }
        // a sign-in link only for this PhoneBox: whatever else holds the port while it is down gets nothing
        if (!AgentProves(port, key))
        {
            if (!Console.IsErrorRedirected) Console.Error.WriteLine($"PhoneBox does not answer on port {port} (or another program does): start PhoneBox first.");
            return;
        }
        var url = LoginUrl(key, port, DateTimeOffset.UtcNow);
        if (OperatingSystem.IsLinux())
        {
            OpenSettingsOnLinux(port, Path.Combine(configDir, KeyFileName), url);
            return;
        }
        try { Open(WriteOpenFile(configDir, url)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Open($"http://127.0.0.1:{port}/"); }
        if (!Console.IsOutputRedirected) Console.WriteLine($"PhoneBox settings: {url}");
    }

    /// <summary>
    /// Linux: the default browser is often a snap (Ubuntu's Firefox and Chromium), which cannot read a file in a hidden
    /// folder such as ~/.config. So the plain page opens (its sign-in box names the key file); the link goes to the
    /// terminal, on stderr, and a desktop notice says where to look. Neither ever holds the code anywhere else.
    /// </summary>
    private static void OpenSettingsOnLinux(int port, string keyFile, string url)
    {
        var terminal = !Console.IsErrorRedirected;
        if (terminal) Console.Error.WriteLine($"PhoneBox settings, signed in (once, within 10 minutes): {url}");
        Open($"http://127.0.0.1:{port}/");
        try
        {
            var notice = new ProcessStartInfo("notify-send") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            notice.ArgumentList.Add("PhoneBox");
            notice.ArgumentList.Add(LinuxNotice(keyFile, terminal));
            using var p = Process.Start(notice);
            p?.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    /// <summary>The desktop notice's text: where to sign in, never the code.</summary>
    internal static string LinuxNotice(string keyFile, bool terminal) => terminal
        ? $"PhoneBox settings: sign in with the link in the terminal, or paste the key from {keyFile}"
        : $"PhoneBox settings: sign in by pasting the key from {keyFile} (PhoneBoxAgent --open-settings in a terminal prints a sign-in link)";

    /// <summary>The tray's and the menu bar's Open Settings: <paramref name="open"/> gets the path of the page to open.</summary>
    public void OpenSettings(Action<string> open)
    {
        try { open(WriteOpenFile(Path.GetDirectoryName(KeyFile)!, LoginUrl())); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { open($"http://127.0.0.1:{Port}/"); }
    }

    // ---------------------------------------------------------------- sessions

    private static string Hash(string cookie) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cookie)));

    /// <summary>Starts a session and returns its token; past <see cref="MaxSessions"/> the one used longest ago ends.</summary>
    internal string NewSession()
    {
        var cookie = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var now = _now().ToUnixTimeSeconds();
        lock (_lock)
        {
            _sessions[Hash(cookie)] = new Session { Created = now, LastUsed = now };
            while (_sessions.Count > MaxSessions) EndSession(_sessions.MinBy(s => s.Value.LastUsed).Key);
        }
        return cookie;
    }

    /// <summary>
    /// Whether a token is a live session of this agent's run; marks it used (a year of not being used ends it).
    /// </summary>
    internal bool SessionValid(string? token) => SessionOf(token) is not null;

    // the hash of a live session's token, marked used; null for anything else
    private string? SessionOf(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        var hash = Hash(token);
        var now = _now().ToUnixTimeSeconds();
        lock (_lock)
        {
            // a dictionary keyed by the hash: what the lookup's timing could tell is about a hash, not about the token
            if (!_sessions.TryGetValue(hash, out var s)) return null;
            if (now - s.LastUsed > (long)SessionIdle.TotalSeconds)
            {
                EndSession(hash);
                return null;
            }
            s.LastUsed = now;
            return hash;
        }
    }

    // under _lock: the session goes, and whatever it still has open is ended
    private void EndSession(string hash)
    {
        _sessions.Remove(hash);
        if (_sessionEnds.Remove(hash, out var end)) { end.Cancel(); end.Dispose(); }
    }

    /// <summary>A token cancelled when the session ends (already cancelled for one that has).</summary>
    internal CancellationToken EndOf(string hash)
    {
        lock (_lock)
        {
            if (!_sessions.ContainsKey(hash)) return new CancellationToken(true);
            if (!_sessionEnds.TryGetValue(hash, out var end)) _sessionEnds[hash] = end = new CancellationTokenSource();
            return end.Token;
        }
    }

    /// <summary>
    /// Ties a request let in with a session to that session (see <see cref="RequestGate"/>): when it ends (Sign out all
    /// browsers, a newer browser taking its place, a year unused) the response is cut off, so a live stream stops. A
    /// WebSocket is closed by its handler instead (<see cref="CloseOnSessionEnd"/>), with a reason.
    /// </summary>
    internal IDisposable? BindToSession(HttpContext ctx)
    {
        if (ctx.Items[SessionEndItem] is not CancellationToken end || ctx.WebSockets.IsWebSocketRequest) return null;
        return end.Register(ctx.Abort);
    }

    /// <summary>
    /// For a WebSocket let in with a session: when the session ends, the socket is closed as a policy violation (1008) and
    /// <paramref name="stop"/> is cancelled a moment later in case the other side does not answer. Null without a session
    /// (the phone's own connections).
    /// </summary>
    public static IDisposable? CloseOnSessionEnd(HttpContext ctx, System.Net.WebSockets.WebSocket ws, CancellationTokenSource stop) =>
        ctx.Items[SessionEndItem] is CancellationToken end
            ? end.Register(() =>
            {
                _ = ws.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, "signed out", CancellationToken.None);
                stop.CancelAfter(TimeSpan.FromSeconds(2));
            })
            : null;

    /// <summary>True once the session a request came in with has ended (false for a request without one).</summary>
    public static bool SessionEnded(HttpContext ctx) => ctx.Items[SessionEndItem] is CancellationToken { IsCancellationRequested: true };

    // The image cookie of a session: made from the key and the session, so every page of one browser gets the same one,
    // and it stops working with its session.
    private string ImageToken(string sessionHash) => Sign(_key, "img:" + sessionHash);

    /// <summary>Whether a value is the image cookie of a live session.</summary>
    internal bool ImageCookieValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 100) return false;
        var given = Encoding.UTF8.GetBytes(value);
        var now = _now().ToUnixTimeSeconds();
        lock (_lock)
            return _sessions.Any(s => now - s.Value.LastUsed <= (long)SessionIdle.TotalSeconds
                && CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(ImageToken(s.Key))));
    }

    /// <summary>How many browsers are signed in.</summary>
    internal int Sessions { get { lock (_lock) return _sessions.Count; } }

    /// <summary>Ends every session: each browser has to sign in again, and what they have open closes.</summary>
    internal void EndAllSessions()
    {
        lock (_lock)
            foreach (var hash in _sessions.Keys.ToList()) EndSession(hash);
    }

    // ---------------------------------------------------------------- checks

    /// <summary>
    /// The key or a live session is on the request, in their headers. A WebSocket cannot send headers from a browser: the
    /// panel's trackpad sends its session token as ?s= on that one request (a URL of the loopback only, never logged).
    /// </summary>
    internal bool Carried(HttpContext ctx)
    {
        if (SessionHash(ctx) is { } session)
        {
            ctx.Items[SessionEndItem] = EndOf(session);
            return true;
        }
        return KeyCarried(ctx);
    }

    // the local key itself, in its header (never a session)
    private bool KeyCarried(HttpContext ctx) =>
        ctx.Request.Headers.TryGetValue(Header, out var given) && given.Count == 1 && Same(given.ToString(), _key);

    /// <summary>
    /// The gate of the hooks' own listeners (<see cref="HookTransport"/>: the Unix socket, the TLS port): only a POST to
    /// /api/hooks/…, with the local key. Reaching the socket already proves the caller is this user; the key is asked
    /// for all the same, so a mistake in the folder's permissions alone opens nothing. A browser's request (an Origin)
    /// is refused: no page has a reason to call these. True when the request may go on; otherwise it was answered here,
    /// with an empty body, so a hook prints nothing and its agent goes on as without PhoneBox.
    /// </summary>
    internal bool AdmitHook(HttpContext ctx)
    {
        var req = ctx.Request;
        ctx.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsPost(req.Method) || !req.Path.StartsWithSegments("/api/hooks") || req.Headers.ContainsKey("Origin"))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return false;
        }
        if (KeyCarried(ctx)) return true;
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return false;
    }

    // the hash of the live session the request carries, or null
    private string? SessionHash(HttpContext ctx)
    {
        var req = ctx.Request;
        if (req.Headers.TryGetValue(SessionHeader, out var token) && token.Count == 1) return SessionOf(token.ToString());
        if (ctx.WebSockets.IsWebSocketRequest && req.Query.TryGetValue("s", out var query) && query.Count == 1) return SessionOf(query.ToString());
        return null;
    }

    private static bool Same(string? given, byte[] expected) =>
        !string.IsNullOrEmpty(given) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), expected);

    /// <summary>A key typed into the settings page (the file's content, so surrounding spaces and a newline count as none).</summary>
    internal bool KeyMatches(string? typed) => Same(typed?.Trim(), _key);

    /// <summary>
    /// True once for a valid login code: signed with this key, at most ten minutes old, and not used before. The used
    /// codes are kept (in memory) until they would have expired anyway.
    /// </summary>
    internal bool Redeem(string? code)
    {
        if (code is null || code.Length > 100) return false;
        var dot = code.IndexOf('.');
        if (dot <= 0 || !long.TryParse(code.AsSpan(0, dot), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var at))
            return false;
        var signature = code[(dot + 1)..];
        if (!Same(signature, Encoding.UTF8.GetBytes(Sign(_key, "login:" + at)))) return false;
        var now = _now().ToUnixTimeSeconds();
        // a minute ahead is allowed: the link is made by another process, which may read the clock a moment later
        if (at > now + 60 || now - at > (long)CodeLifetime.TotalSeconds) return false;
        lock (_lock)
        {
            foreach (var old in _usedCodes.Where(u => u.Value < now).Select(u => u.Key).ToList()) _usedCodes.Remove(old);
            return _usedCodes.TryAdd(signature, at + (long)CodeLifetime.TotalSeconds);
        }
    }

    /// <summary>A one-time code for <see cref="ExchangeLifetime"/>, which the page trades for a session at the login endpoint.</summary>
    internal string NewExchange()
    {
        var code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var now = _now().ToUnixTimeMilliseconds();
        lock (_lock)
        {
            foreach (var old in _exchange.Where(e => e.Value < now).Select(e => e.Key).ToList()) _exchange.Remove(old);
            _exchange[Hash(code)] = now + (long)ExchangeLifetime.TotalMilliseconds;
        }
        return code;
    }

    /// <summary>True once for a code from <see cref="NewExchange"/> that has not expired.</summary>
    internal bool RedeemExchange(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 100) return false;
        var now = _now().ToUnixTimeMilliseconds();
        lock (_lock) return _exchange.Remove(Hash(code), out var expires) && expires >= now;
    }

    // Wrong keys typed in the last minute, this one counted: past the limit the answer is 429. The right key always gets
    // in (the key has 256 bits, so the limit only keeps a local process from hammering the endpoint).
    private bool WrongKeyAllowed()
    {
        var now = _now().ToUnixTimeMilliseconds();
        lock (_lock)
        {
            while (_failedLogins.Count > 0 && now - _failedLogins.Peek() >= 60_000) _failedLogins.Dequeue();
            if (_failedLogins.Count >= LoginsPerMinute) return false;
            _failedLogins.Enqueue(now);
            return true;
        }
    }

    // the image cookie (see ImagePaths); plain HTTP on loopback: no Secure flag, or the browser would not keep it
    private void SetImageCookie(HttpContext ctx, string? sessionHash) =>
        ctx.Response.Cookies.Append(ImageCookieName, sessionHash is null ? "" : ImageToken(sessionHash), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            MaxAge = sessionHash is null ? TimeSpan.Zero : SessionIdle,
            IsEssential = true,
        });

    /// <summary>
    /// The local port's part of the request gate: <see cref="Admission.Answered"/> when it answered the request itself (a
    /// refusal, 401 <c>{"error":"local-key"}</c>; a login, by <see cref="LoginPath"/> or a login link; a sign-out),
    /// otherwise whether it carried the key or a session (only then may it act as the phone) or was let through without.
    /// </summary>
    internal async Task<Admission> AdmitAsync(HttpContext ctx, bool spotifyCallback, LanConfig lan)
    {
        var req = ctx.Request;
        var path = req.Path;
        var read = HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method);
        if (HttpMethods.IsPost(req.Method) && path == LoginPath)
        {
            await LoginAsync(ctx);
            return Admission.Answered;
        }
        if (HttpMethods.IsPost(req.Method) && path == HelloPath)
        {
            await HelloAsync(ctx);
            return Admission.Answered;
        }
        if (read && path == "/" && req.Query.TryGetValue("k", out var code))
        {
            // the code leaves the address bar at once; one that does not work (expired, used) still shows the page, which
            // then offers to sign in
            if (code.Count == 1 && Redeem(code.ToString()))
            {
                // The page gets a one-time code in the fragment and trades it for its session token at the login endpoint.
                // Not the token itself: the address, fragment included, stays in the browser's history. The code is
                // useless thirty seconds later, and once the page has used it.
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
                ctx.Response.Redirect("/#c=" + NewExchange());
                return Admission.Answered;
            }
        }
        if (Carried(ctx))
        {
            if (!HttpMethods.IsPost(req.Method) || (path != LogoutAllPath && path != ImageCookiePath)) return Admission.Keyed;
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.ContentType = "application/json; charset=utf-8";
            if (path == ImageCookiePath)
            {
                // a signed-in page asks for its image cookie (it may have been cleared, or the page signed in elsewhere)
                if (SessionHash(ctx) is not { } session) { await RefuseAsync(ctx, StatusCodes.Status400BadRequest, "no-session"); return Admission.Answered; }
                SetImageCookie(ctx, session);
                await ctx.Response.WriteAsync("{\"ok\":true}");
                return Admission.Answered;
            }
            EndAllSessions();
            SetImageCookie(ctx, null);
            await ctx.Response.WriteAsync("{\"ok\":true}");
            return Admission.Answered;
        }
        // nothing secret: the settings page's HTML and the panel's files (both ask the API for everything else)
        if (read && (path == "/" || path == "/favicon.ico" || path.StartsWithSegments("/panel"))) return Admission.Open;
        if (spotifyCallback) return Admission.Open;
        // a picture the panel shows with <img src>: the image cookie, and only for these paths
        if (read && ImagePaths.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase))
            && req.Cookies.TryGetValue(ImageCookieName, out var image) && ImageCookieValid(image))
            return Admission.Open;
        if (read && path == "/api/info")
        {
            // setup scripts and CI ask it to see the agent is up: they get the version and the system only
            ctx.Items[GuestItem] = true;
            return Admission.Open;
        }
        // the webhook key works here as on the Wi-Fi port, with the same limits (it only sends, ?token= only on a send), so a
        // script can use one key from this computer and others; reading or deleting pushed values takes the local key
        if (Lan.CarriesWebhookKey(lan, req.Method, path, req.Headers.Authorization, req.Query["token"]))
        {
            ctx.Items[WebhookItem] = true; // the gate refuses it a key MQTT owns, as on Wi-Fi
            return Admission.Open;
        }
        await RefuseAsync(ctx, StatusCodes.Status401Unauthorized);
        return Admission.Answered;
    }

    /// <summary>True for an /api/info request that carried no key (see <see cref="AdmitAsync"/>).</summary>
    public static bool IsGuest(HttpContext ctx) => ctx.Items.ContainsKey(GuestItem);

    /// <summary>True for a request let in with the webhook key, not the local key (see <see cref="AdmitAsync"/>).</summary>
    public static bool CameWithWebhookKey(HttpContext ctx) => ctx.Items.ContainsKey(WebhookItem);

    // The key file's path is not a secret, and the settings page shows it so the user can paste the key. A hook gets an
    // empty body: whatever it printed would be taken as its answer (Cursor blocks the command on one it cannot read).
    private Task RefuseAsync(HttpContext ctx, int status, string error = "local-key")
    {
        ctx.Response.StatusCode = status;
        ctx.Response.Headers.CacheControl = "no-store";
        if (ctx.Request.Path.StartsWithSegments("/api/hooks")) return Task.CompletedTask;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(new { error, keyFile = KeyFile }));
    }

    /// <summary>
    /// POST {"nonce":"…","hint":"…"} or {"nonce":"…","key":true}: the agent's proof that it is this PhoneBox, for a nonce
    /// the asker picked. With a hint (the first 8 hex digits of the SHA-256 of a session token, which tells nothing about
    /// the token) the proof is HMAC-SHA256 keyed with that hash, which only this agent stores and only the token's holder
    /// can compute; with "key" it is keyed with the local key (the sign-in box with a typed key, the opener). Another
    /// program on the port cannot answer either, so nothing secret is sent to it. 401 local-key for a session that is not
    /// there any more (sign in again).
    /// </summary>
    private async Task HelloAsync(HttpContext ctx)
    {
        if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 1024;
        string? nonce = null, hint = null;
        var withKey = false;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("nonce", out var n) && n.ValueKind == JsonValueKind.String) nonce = n.GetString();
                if (root.TryGetProperty("hint", out var h) && h.ValueKind == JsonValueKind.String) hint = h.GetString();
                withKey = root.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.True;
            }
        }
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException) { }
        if (nonce is null || !Regex.IsMatch(nonce, "^[A-Za-z0-9_-]{16,128}$") || (!withKey && (hint is null || !Regex.IsMatch(hint, "^[0-9a-f]{8}$"))))
        {
            await RefuseAsync(ctx, StatusCodes.Status400BadRequest, "bad-hello");
            return;
        }
        byte[]? proofKey = withKey ? _key : null;
        if (proofKey is null)
        {
            var now = _now().ToUnixTimeSeconds();
            lock (_lock)
                proofKey = _sessions.Where(x => x.Key.StartsWith(hint!, StringComparison.Ordinal) && now - x.Value.LastUsed <= (long)SessionIdle.TotalSeconds)
                    .Select(x => Convert.FromHexString(x.Key)).FirstOrDefault();
        }
        if (proofKey is null) { await RefuseAsync(ctx, StatusCodes.Status401Unauthorized); return; }
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { proof = HelloProof(proofKey, nonce) }));
    }

    /// <summary>The answer to a hello: base64url(HMAC-SHA256(key, "phonebox-hello:" + nonce)).</summary>
    internal static string HelloProof(byte[] key, string nonce) => Sign(key, "phonebox-hello:" + nonce);

    /// <summary>
    /// Whether the program on 127.0.0.1:<paramref name="port"/> is the PhoneBox of this key: it answers a fresh nonce with
    /// the proof only that agent can make. Tried for a few seconds (a second start may come while the first is starting).
    /// </summary>
    internal static bool AgentProves(int port, string key, TimeSpan? wait = null)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
        var until = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(6));
        do
        {
            var nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
            try
            {
                using var res = http.PostAsync($"http://127.0.0.1:{port}{HelloPath}",
                    new StringContent(JsonSerializer.Serialize(new { nonce, key = true }), Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
                if (!res.IsSuccessStatusCode) return false;
                using var doc = JsonDocument.Parse(res.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                return doc.RootElement.TryGetProperty("proof", out var p) && p.ValueKind == JsonValueKind.String
                    && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p.GetString()!), Encoding.UTF8.GetBytes(HelloProof(Encoding.UTF8.GetBytes(key), nonce)));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { Thread.Sleep(500); }
        } while (DateTime.UtcNow < until);
        return false;
    }

    // POST {"key":"…"}: the key from the file, typed into the settings page; or {"code":"…"} from a login link's #c=
    private async Task LoginAsync(HttpContext ctx)
    {
        if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 1024;
        string? typed = null, exchange = null;
        try
        {
            var buffer = new byte[1025];
            var n = 0;
            int read;
            while (n < buffer.Length && (read = await ctx.Request.Body.ReadAsync(buffer.AsMemory(n), ctx.RequestAborted)) > 0) n += read;
            if (n > 1024) { await RefuseAsync(ctx, StatusCodes.Status413PayloadTooLarge, "too-large"); return; }
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, n));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String)
                typed = k.GetString();
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                exchange = c.GetString();
        }
        catch (JsonException) { }
        catch (BadHttpRequestException) { await RefuseAsync(ctx, StatusCodes.Status413PayloadTooLarge, "too-large"); return; }
        // a login link's code: random and good for thirty seconds, so a wrong one counts against nothing
        if (exchange is not null && typed is null)
        {
            if (!RedeemExchange(exchange)) { await RefuseAsync(ctx, StatusCodes.Status401Unauthorized); return; }
        }
        else if (!KeyMatches(typed))
        {
            var allowed = WrongKeyAllowed();
            await RefuseAsync(ctx, allowed ? StatusCodes.Status401Unauthorized : StatusCodes.Status429TooManyRequests,
                allowed ? "local-key" : "too-many-attempts");
            return;
        }
        // the token in the answer's body, for the page's script to keep (see SessionHeader)
        var token = NewSession();
        SetImageCookie(ctx, Hash(token));
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { ok = true, session = token }));
    }
}

/// <summary>
/// The coding-agent hooks' commands. They send <see cref="LocalAuth.Header"/> from the header file, read when they run (so
/// a new key needs no new install), and they reach the agent only through <see cref="HookTransport"/> (a private Unix
/// socket, or TLS to a pinned key), which shows it is this PhoneBox before the key or the request leaves the hook. Hooks
/// installed by older versions post plainly to the local port, some without the key; at start the agent writes its own
/// entries anew, as an install would (<see cref="Migrate"/>).
/// </summary>
internal static class LocalAuthHooks
{
    /// <summary>
    /// curl's argument that reads the header from the file (curl 7.55 or later; Windows 10 and later ship one). Quoted for
    /// sh, or for cmd, PowerShell and Git Bash (curl.exe, a Windows path, which cannot hold a double quote). Those expand
    /// $ and ` (Git Bash, PowerShell) and %NAME% (cmd) even inside double quotes, and no one quoting works in all three:
    /// a Windows path with any of them gets null, and the hook sends no key (see <see cref="Migrate"/>, which says so).
    /// </summary>
    internal static string? CurlArg(string headerFile, bool windows) => windows
        ? headerFile.IndexOfAny(['$', '`', '%', '"']) >= 0 ? null : $"-H \"@{headerFile}\""
        : $"-H {ShQuote("@" + headerFile)}";

    /// <summary>One word for sh: single quotes, a ' inside written as '\''.</summary>
    internal static string ShQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    /// <summary>
    /// One literal PowerShell string. In a single-quoted string the typographic quotes ‘ ’ ‚ ‛ end it too, so they are
    /// doubled like '. PowerShell expands nothing in it ($, `, %), so every Windows path can be written this way.
    /// </summary>
    internal static string PowerShellQuote(string text) => "'" + Regex.Replace(text, "['\u2018-\u201B]", "$0$0") + "'";

    /// <summary>
    /// curl's connection options, its time limit and the URL of a hook, from the connection options on. The URL always
    /// names the local port, which tells whose hook it is; <paramref name="transport"/> (null only in tests that do not ask
    /// for one) makes curl connect through the socket or to the pinned TLS port instead.
    /// </summary>
    internal static string CurlTarget(int port, string endpoint, bool windows, HookTransport? transport) =>
        (transport is null ? "" : transport.CurlArgs(port, windows) + " ")
        + $"--max-time 3600 -X POST {transport?.Scheme(windows) ?? "http"}://127.0.0.1:{port}{endpoint}";

    /// <summary>
    /// Whether one of our hook entries is of this version: it reads the header file (or cannot, see <see cref="CurlArg"/>)
    /// and connects the way the agent serves hooks now. Always true when no header file is in use (tests that do not ask
    /// for one). An older entry counts as not installed, so the settings page offers Install, which writes it anew.
    /// </summary>
    internal static bool Current(JsonNode? hook) => Current(hook, LocalAuth.HookHeaderFile, HookTransport.Current);

    internal static bool Current(JsonNode? hook, string? headerFile, HookTransport? transport = null)
    {
        if (headerFile is null || hook is not JsonObject o || o["command"] is not JsonValue v || !v.TryGetValue<string>(out var command))
            return true;
        var keyed = command.Contains(LocalAuth.HeaderFileName, StringComparison.Ordinal)
            || (command.StartsWith("curl.exe", StringComparison.Ordinal) && CurlArg(headerFile, windows: true) is null);
        return keyed && (transport is null
            || command.Contains(transport.Marker(command.Contains("curl.exe", StringComparison.Ordinal)), StringComparison.Ordinal));
    }

    /// <summary>
    /// The header file as a hook inside WSL sees it: C:\Users\… is /mnt/c/Users/… there (WSL's default mount). Null for a
    /// path that is not on a drive letter: that hook then sends no key and is refused, as before an install.
    /// </summary>
    internal static string? WslPath(string? windowsPath)
    {
        if (windowsPath is not { Length: >= 3 } p || !char.IsAsciiLetter(p[0]) || p[1] != ':' || p[2] is not ('\\' or '/')) return null;
        return "/mnt/" + char.ToLowerInvariant(p[0]) + p[2..].Replace('\\', '/');
    }

    /// <summary>
    /// The command a fresh install writes for one of our entries on <paramref name="endpoint"/> of <paramref name="port"/>,
    /// in the same form (curl, curl.exe, or Cursor's PowerShell); null when the entry is already that, or is not a command
    /// PhoneBox writes (the user's own script that calls the URL). The whole command is written anew rather than patched,
    /// so nothing an older version put around the connection (a plain URL, no -f) survives.
    /// </summary>
    internal static string? Upgrade(string command, int port, string endpoint, string headerFile, HookTransport? transport = null)
    {
        string fresh;
        if (endpoint == CursorHook.Endpoint)
        {
            // the Windows hook is PowerShell (with Invoke-WebRequest before, curl.exe now); in WSL, Linux and macOS it is curl
            var powerShell = command.StartsWith("$ProgressPreference", StringComparison.Ordinal) || command.Contains("Invoke-WebRequest", StringComparison.Ordinal);
            if (!powerShell && !command.StartsWith("curl ", StringComparison.Ordinal)) return null;
            fresh = CursorHook.HookCommand(port, powerShell, headerFile, transport);
        }
        else
        {
            if (!command.StartsWith("curl ", StringComparison.Ordinal) && !command.StartsWith("curl.exe ", StringComparison.Ordinal)) return null;
            fresh = ClaudeHook.CommandFor(port, endpoint, command.StartsWith("curl.exe", StringComparison.Ordinal), headerFile, transport);
        }
        return fresh == command ? null : fresh;
    }

    // every endpoint a hook command of PhoneBox posts to
    private static readonly string[] Endpoints =
        [ClaudeHook.Endpoint, ClaudeHook.ContinuedEndpoint, ClaudeHook.StopEndpoint, CodexHook.Endpoint, WorkBuddyHook.Endpoint, CursorHook.Endpoint];

    /// <summary>
    /// Writes PhoneBox's entries for this port in one hooks file (Claude Code, Codex and WorkBuddy settings, Cursor's
    /// hooks.json) as a fresh install would: with the key and through <paramref name="transport"/>. Only the command text
    /// of those entries changes, nothing else in the file. Entries for another port belong to another PhoneBox (a test
    /// instance) and stay. True when the file was written.
    /// </summary>
    internal static bool MigrateJson(string path, int port, string headerFile, HookTransport? transport = null, Action<string>? wrote = null)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        if (!text.Contains($"127.0.0.1:{port}/", StringComparison.Ordinal)) return false;
        var root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (root is not JsonObject obj || obj["hooks"] is not JsonObject hooks) return false;
        var changed = false;
        foreach (var hook in Commands(hooks))
        {
            var command = hook["command"]!.GetValue<string>();
            foreach (var endpoint in Endpoints)
            {
                // without the scheme: http before, https for a hook that uses TLS
                if (!ClaudeHook.IsOurs(hook, endpoint) || !command.Contains($"127.0.0.1:{port}{endpoint}", StringComparison.Ordinal)) continue;
                if (Upgrade(command, port, endpoint, headerFile, transport) is { } upgraded) { hook["command"] = upgraded; changed = true; }
                break;
            }
        }
        if (!changed) return false;
        // as an install does: a backup of what was there, then the new file moved over it, both owner-only
        AppPaths.WriteAllTextPrivate(path + ".phonebox.bak", text);
        wrote?.Invoke(path + ".phonebox.bak");
        var tmp = path + ".tmp";
        AppPaths.WriteAllTextPrivate(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        try { File.Move(tmp, path, overwrite: true); }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        wrote?.Invoke(path);
        return true;
    }

    // every object with a string "command" under "hooks", in Claude Code's shape (event → groups → hooks) and Cursor's
    // (event → hooks)
    private static IEnumerable<JsonObject> Commands(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["command"] is JsonValue v && v.TryGetValue<string>(out _)) yield return o;
                foreach (var (_, child) in o.ToList()) foreach (var c in Commands(child)) yield return c;
                break;
            case JsonArray a:
                foreach (var child in a.ToList()) foreach (var c in Commands(child)) yield return c;
                break;
        }
    }

    /// <summary>
    /// Rewrites PhoneBox's Pi extension for this port when it does not read the key or does not connect through
    /// <paramref name="transport"/> yet, with the seconds and the label it was installed with. True when the file was written.
    /// </summary>
    internal static bool MigratePi(string path, int port, string headerFile, HookTransport? transport = null)
    {
        if (!PiHook.Installed(path)) return false;
        var text = File.ReadAllText(path);
        if (!text.Contains($"\"http://127.0.0.1:{port}{PiHook.Endpoint}\"", StringComparison.Ordinal)
            || (text.Contains(PiHook.HeaderFileLine(headerFile), StringComparison.Ordinal) && text.Contains(PiHook.TransportLines(transport), StringComparison.Ordinal)))
            return false;
        var seconds = Regex.Match(text, @"PHONEBOX_TIMEOUT_MS = (\d+) \* 1000") is { Success: true } m && int.TryParse(m.Groups[1].Value, out var s) ? s - 5 : 60;
        var source = text.Contains($"PHONEBOX_SOURCE = \"{PiHook.GentleShellSource}\"", StringComparison.Ordinal) ? PiHook.GentleShellSource : PiHook.PiSource;
        if (PiHook.Configure(true, port, seconds, path, source, headerFile, transport) is { } error) throw new IOException(error);
        return true;
    }

    internal static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(5);

    /// <summary>
    /// From the start, off the request path: every installed hook of this agent's port is written as a fresh install
    /// would (Claude Code, also in its extra folders and the WSL distros it went to, Codex, WorkBuddy, Cursor, Pi). A WSL
    /// distro that is not running is not started for it: it is looked at again every few minutes until each one was seen
    /// running. Each file written is logged; a file that cannot be read or written is logged once and skipped, never thrown.
    /// </summary>
    internal static async Task MigrateAsync(int port, string headerFile, HookTransport? transport, Func<AgentConfig> cfg, ILogger log, CancellationToken stop)
    {
        if (OperatingSystem.IsWindows() && CurlArg(headerFile, windows: true) is null)
            log.LogWarning("hooks: the folder of {Path} has $, `, % or \" in its name, which the shells hooks run in would change: " +
                "the curl hooks cannot send the local key. Start PhoneBox with --config in another folder", headerFile);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (Migrate(port, headerFile, transport, cfg(), log, done) > 0)
        {
            try { await Task.Delay(RetryEvery, stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One round of <see cref="MigrateAsync"/>: the files not in <paramref name="done"/>; returns how many WSL files
    /// wait for their distro to run.</summary>
    internal static int Migrate(int port, string headerFile, HookTransport? transport, AgentConfig cfg, ILogger log, ISet<string> done)
    {
        var wslHeader = WslPath(headerFile);
        void Json(string path, bool wsl)
        {
            var header = wsl ? wslHeader : headerFile;
            if (header is null || !done.Add(path)) return;
            try
            {
                var written = new List<string>();
                // a distro cannot open the Windows agent's socket: its hooks use TLS
                if (!MigrateJson(path, port, header, wsl ? transport?.WithoutSocket() : transport, written.Add)) return;
                // a file written through \\wsl.localhost comes out 0644; the hooks' own install makes it owner-only again
                if (wsl && WslHookInstalls.RestrictInDistro(written) is { } restrictError)
                    log.LogWarning("hooks: {Path}: {Error}", path, restrictError);
                log.LogInformation("hooks: {Path} now checks it reaches PhoneBox before it sends anything", path);
                if (path == CodexHook.HooksPath)
                {
                    // Codex skips a changed hook until it is trusted again: the settings page says so too
                    CodexHook.SetRetrust(true);
                    log.LogWarning("hooks: PhoneBox updated the Codex hook: start a new Codex session and trust it again (/hooks, or Settings › Hooks)");
                }
            }
            catch (Exception ex) { log.LogWarning("hooks: could not update {Path}: {Message}", path, ex.Message); }
        }
        var waiting = 0;
        try
        {
            foreach (var t in ClaudeHook.AllTargets(cfg.Claude).Where(t => t.Exists))
                if (t.Running) Json(t.Path, t.Wsl);
                else if (!done.Contains(t.Path)) waiting++;
            Json(CodexHook.HooksPath, false);
            Json(WorkBuddyHook.SettingsPath, false);
            Json(CursorHook.HooksPath, false);
            var (cursorWsl, cursorStopped) = WslHookInstalls.Targets(cfg.Cursor.WatchWsl, () => WslHomes.Running(),
                CursorHook.Remembered(CursorHook.WslInstallsPath), ".cursor", "hooks.json");
            foreach (var path in cursorWsl) Json(path, true);
            waiting += cursorStopped.Count(p => !done.Contains(p));
            foreach (var t in PiHook.Targets().Where(t => t.Installed && done.Add(t.Path)))
            {
                try { if (MigratePi(t.Path, port, headerFile, transport)) log.LogInformation("hooks: {Path} now checks it reaches PhoneBox before it sends anything", t.Path); }
                catch (Exception ex) { log.LogWarning("hooks: could not update {Path}: {Message}", t.Path, ex.Message); }
            }
        }
        catch (Exception ex) { log.LogWarning("hooks: not every hook was updated: {Message}", ex.Message); }
        return waiting;
    }
}
