using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PhoneBox.Agent;

/// <summary>
/// Wi-Fi / Tailscale access. The phone pairs over USB or with a QR code: it receives the PC's addresses, a key of its own
/// (see <see cref="PhoneKeys"/>) and the SHA-256 fingerprint of a self-signed TLS certificate. Afterwards it talks HTTPS to
/// the LAN port and trusts only that exact certificate (pinning), so nobody on the network can read or impersonate the agent.
/// </summary>
public static class Lan
{
    /// <summary>Loads the agent's TLS certificate, creating it on first use.</summary>
    public static X509Certificate2 Certificate(string? configDir = null)
    {
        var dir = string.IsNullOrEmpty(configDir) ? AppPaths.ConfigDir : configDir;
        var certPath = Path.Combine(dir, "lan-cert.pfx");
        if (File.Exists(certPath))
        {
            AppPaths.RestrictToOwner(certPath);
            try { return X509CertificateLoader.LoadPkcs12FromFile(certPath, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable); }
            catch { /* corrupt: recreate below */ }
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=PhoneBox agent ({Environment.MachineName})", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server auth
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        Directory.CreateDirectory(dir);
        using (var dst = AppPaths.CreatePrivate(certPath)) dst.Write(cert.Export(X509ContentType.Pfx));
        // Re-import so Windows TLS (SChannel) gets a persisted key.
        return X509CertificateLoader.LoadPkcs12FromFile(certPath, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    public static string Fingerprint(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();

    /// <summary>
    /// The agent runs as a systemd or launchd service, which restarts it on its own: started by systemd (its parent is the
    /// service manager, and INVOCATION_ID names the unit's run) or by launchd (its parent is launchd, PID 1, and
    /// XPC_SERVICE_NAME holds the job's label; a Terminal shell has "0" there). A marker inherited by a shell does not count,
    /// as the shell is the parent then. Never on Windows, where the agent starts at sign-in and nothing restarts it.
    /// </summary>
    internal static bool RunsUnderSupervisor(Func<string, string?>? env = null, Func<string?>? parentName = null)
    {
        if (OperatingSystem.IsWindows()) return false;
        env ??= Environment.GetEnvironmentVariable;
        parentName ??= ParentName;
        if (OperatingSystem.IsMacOS())
            return env("XPC_SERVICE_NAME") is { Length: > 0 } name && name != "0" && parentName() == "launchd";
        return !string.IsNullOrEmpty(env("INVOCATION_ID")) && parentName() == "systemd";
    }

    /// <summary>The name of the process that started the agent (Linux: /proc; macOS: PID 1 is launchd), or null.</summary>
    private static string? ParentName()
    {
        try
        {
            var ppid = getppid();
            if (OperatingSystem.IsMacOS()) return ppid == 1 ? "launchd" : null;
            return File.ReadAllText($"/proc/{ppid}/comm").Trim();
        }
        catch { return null; }
    }

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int getppid();

    /// <summary>
    /// Why a port cannot be opened on <paramref name="address"/> (every interface by default), or null when it can:
    /// "reserved" (access denied: a port range Windows keeps for itself, or a program that holds the port exclusively),
    /// "in-use" (another program listens on it) or "failed". Checked before the agent starts listening, so a bad Wi-Fi
    /// port turns Wi-Fi off instead of stopping the whole agent, and a taken local port is explained (#710).
    /// </summary>
    public static string? PortProblem(int port, IPAddress? address = null)
    {
        try
        {
            // disposed also when Start fails in Bind (a supervised start probes again every five seconds)
            var probe = new TcpListener(address ?? IPAddress.Any, port);
            try { probe.Start(); }
            finally { probe.Dispose(); }
            return null;
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode switch
            {
                SocketError.AccessDenied => "reserved",
                SocketError.AddressAlreadyInUse => "in-use",
                _ => "failed",
            };
        }
    }

    /// <summary>Addresses the phone can try: private LAN IPv4 addresses first, then Tailscale (100.64.0.0/10).</summary>
    public static IReadOnlyList<string> Addresses()
    {
        var lan = new List<string>();
        var tailscale = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var desc = ni.Description + " " + ni.Name;
            var isTailscale = desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);
            var props = ni.GetIPProperties();
            var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
            if (!isTailscale && ShouldSkipAdapter(desc, hasGateway)) continue;
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 100 && b[1] is >= 64 and <= 127) tailscale.Add(ua.Address.ToString());
                else if (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)) lan.Add(ua.Address.ToString());
            }
        }
        return lan.Concat(tailscale).Distinct().ToList();
    }

    /// <summary>
    /// Virtual adapters (Hyper-V, WSL, VMware, Bluetooth PAN) are skipped unless one owns an IPv4 default
    /// gateway: a Hyper-V external switch takes over the physical NIC's address and route, so dropping it
    /// would leave the pairing link with no usable host. Host-only and NAT virtual adapters have no
    /// gateway, so they are skipped as before.
    /// </summary>
    internal static bool ShouldSkipAdapter(string desc, bool hasIpv4Gateway) =>
        !hasIpv4Gateway && (desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || desc.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) || desc.Contains("WSL", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) || desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase));

    public static bool Matches(string? header, string token)
    {
        if (header is null || !header.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        var given = System.Text.Encoding.UTF8.GetBytes(header[7..]);
        var expected = System.Text.Encoding.UTF8.GetBytes(token);
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    public static bool MatchesQuery(string? given, string token) =>
        !string.IsNullOrEmpty(given) && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(token));

    /// <summary>Endpoints the phone may use over Wi-Fi. Settings, tests and pairing stay local-only.</summary>
    public static bool AllowedOverLan(PathString path) =>
        path == "/api/controls/spotify/state" || path.StartsWithSegments("/api/controls/spotify/action")
        || path == "/api/controls/plex/state" || path.StartsWithSegments("/api/controls/plex/action")
        || path == "/api/controls/state" || path == "/api/controls/levels" || path == "/api/controls/listen" || path.StartsWithSegments("/api/controls/radio-logo") || path.StartsWithSegments("/api/controls/command") || path.StartsWithSegments("/api/controls/obs")
        || path.StartsWithSegments("/api/state") || path.StartsWithSegments("/api/config") || path.StartsWithSegments("/api/art")
        || path.StartsWithSegments("/api/media") || path.StartsWithSegments("/api/volume") || path.StartsWithSegments("/api/quotas")
        || path == "/api/stocks" || path == "/api/stocks/minutes"
        || path == "/api/guba"
        // the Synced lyrics widget: the playing track's lyrics (LRCLIB is asked only for a widget with its lookup on)
        || path == "/api/lyrics" || path == "/api/wallpaper" || path == "/api/llamaswap"
        // the MQTT widget: the connection's state, the time of its last message and a kind of error, nothing else (never the
        // broker, the user name or a topic), and its actions, sent by id (the topics and payloads are set on this computer;
        // the agent runs an action only for a widget that lists it with its control option on). The values come through the
        // push store; /api/mqtt/test stays local
        || path == "/api/mqtt/status" || path.StartsWithSegments("/api/mqtt/action")
        || path.StartsWithSegments("/api/work") || path.StartsWithSegments("/api/procs") || path.StartsWithSegments("/api/run")
        || path.StartsWithSegments("/api/apps") || path.StartsWithSegments("/api/shortcuts/icon") || path.StartsWithSegments("/api/console") || path == "/api/dictate"
        // the Steam library widget: the list of installed games, an installed game's cover (the tiles' <img>), and starting a
        // game (off unless the asking widget, on an enabled page, allows it). /api/steam/games, the settings page's picker, stays local.
        || path == "/api/steam/library" || path == "/api/steam/cover" || path == "/api/steam/launch"
        || path.StartsWithSegments("/api/widget") || path.StartsWithSegments("/api/calendar") || path.StartsWithSegments("/api/feeds") || path.StartsWithSegments("/api/photos") || path == "/api/camera" || path == "/api/spectrum" || path.StartsWithSegments("/api/docker") || path.StartsWithSegments("/api/obs") || path.StartsWithSegments("/api/discord") || path == "/api/steam" || path == "/api/steam/avatar" || path == "/api/slack" || path.StartsWithSegments("/api/batteries") || path.StartsWithSegments("/api/ha/states") || path.StartsWithSegments("/api/ha/toggle") || path.StartsWithSegments("/api/approvals") || path.StartsWithSegments("/api/rules/pause") || path.StartsWithSegments("/api/phone/battery") || path.StartsWithSegments("/api/stream") || path.StartsWithSegments("/api/trackpad") || path == "/api/pair/claim" || path == "/api/pair/upgrade" || path == "/api/wake/macs"
        // Sentry: the phone's state, events and photos, the commands for its own device and the read API (each endpoint
        // checks who may do what, see SentryEndpoints); /api/sentry/forget stays local
        || (path.StartsWithSegments("/api/sentry") && !path.StartsWithSegments("/api/sentry/forget"))
        || path == "/api/bridge/clipboard" || path == "/api/bridge/stream" || path == "/api/bridge/notification" || IsWebhook(path);

    /// <summary>
    /// The one Wi-Fi path that needs no key: a phone pairing without USB trades a one-time code for it (see
    /// <see cref="PairingCodes"/>). The endpoint checks the code; everything else still needs the paired key.
    /// </summary>
    public static bool IsPairingClaim(string method, PathString path) => method == "POST" && path == "/api/pair/claim";

    /// <summary>
    /// The webhook API's paths, which the Wi-Fi port serves: the phone's key reaches all of them (the phone reads the
    /// pushed values). The webhook key opens only part of them: see <see cref="IsWebhookSend"/>.
    /// </summary>
    public static bool IsWebhook(PathString path) =>
        path.StartsWithSegments("/api/push") || path.StartsWithSegments("/api/notify")
        || path.StartsWithSegments("/api/goto") || path.StartsWithSegments("/api/refresh");

    /// <summary>
    /// What the webhook key opens: sending, nothing else. POST/PUT /api/push/{key}, POST /api/notify, POST /api/goto/{page}
    /// and POST /api/refresh. That key travels in URLs (?token=) and sits in scripts on other machines, so it must not read
    /// the pushed values (MQTT sensor readings among them) or delete them: GET and DELETE on /api/push need the phone's key
    /// on Wi-Fi or the local key on this computer. A push must name exactly one key, so the MQTT check
    /// (<see cref="WebhookWriteRefusal"/>) sees the key the endpoint writes.
    /// </summary>
    public static bool IsWebhookSend(string method, PathString path)
    {
        var post = HttpMethods.IsPost(method);
        // one trailing slash allowed, as routing (and the push and goto checks below) allow it
        if (post && (path == "/api/notify" || path == "/api/notify/" || path == "/api/refresh" || path == "/api/refresh/")) return true;
        if (post && path.StartsWithSegments("/api/goto", out var page)) return OneSegment(page) is not null;
        return PushKey(method, path) is not null;
    }

    /// <summary>The key of a POST/PUT /api/push/{key}, or null for any other request.</summary>
    internal static string? PushKey(string method, PathString path) =>
        (HttpMethods.IsPost(method) || HttpMethods.IsPut(method)) && path.StartsWithSegments("/api/push", out var rest) ? OneSegment(rest) : null;

    // "/key", or "/key/" (routing ignores a trailing slash), is "key"; no segment or more than one is null
    private static string? OneSegment(PathString rest)
    {
        var s = rest.Value ?? "";
        if (s.Length < 2 || s[0] != '/') return null;
        s = s.EndsWith('/') ? s[1..^1] : s[1..];
        return s.Length == 0 || s.Contains('/') ? null : s;
    }

    /// <summary>
    /// True when a request carries the webhook key for something that key may do (<see cref="IsWebhookSend"/>): in
    /// <c>Authorization: Bearer</c>, or in <c>?token=</c> for senders that cannot set headers. Every send is a POST or a
    /// PUT, so a key in a URL never opens a GET, the kind of link that ends up in browser histories and chat previews.
    /// The Wi-Fi port and the local port both decide with this.
    /// </summary>
    internal static bool CarriesWebhookKey(LanConfig lan, string method, PathString path, string? authorization, string? queryToken) =>
        IsWebhookSend(method, path) && !string.IsNullOrEmpty(lan.WebhookToken)
        && (Matches(authorization, lan.WebhookToken) || MatchesQuery(queryToken, lan.WebhookToken));

    /// <summary>
    /// The push keys MQTT fills: the subscriptions' keys and the actions' state keys. A toggle action picks its on or off
    /// message from its state key, and a rule can run a shortcut on a reading, so a webhook sender (whose key is in URLs
    /// and on other machines) could otherwise fake a sensor or make the next tap on a lock send the wrong command. They
    /// stay MQTT's while they are in the settings, MQTT on or off, so switching MQTT off for a while does not hand them over.
    /// </summary>
    internal static bool MqttOwns(MqttConfig mqtt, string key) =>
        mqtt.Subscriptions.Any(s => string.Equals(s.Key, key, StringComparison.Ordinal))
        || mqtt.Actions.Any(a => string.Equals(a.StateKey, key, StringComparison.Ordinal));

    /// <summary>
    /// Why a request let in with the webhook key may not go on, or null when it may: a push to a key MQTT owns (see
    /// <see cref="MqttOwns"/>). The gate answers 403 with this as the error. The phone's key and the local key may write
    /// any key: they already hold the settings.
    /// </summary>
    internal static string? WebhookWriteRefusal(MqttConfig mqtt, string method, PathString path) =>
        PushKey(method, path) is { } key && MqttOwns(mqtt, key)
            ? $"the key \"{key}\" is filled by MQTT (Settings › General › MQTT), so the webhook key cannot write it"
            : null;

    internal enum LanAccess { Denied, Phone, Webhook, PairingClaim }

    internal static LanAccess AuthorizeRequest(LanConfig lan, string method, PathString path, string origin, string? authorization, string? queryToken) =>
        AuthorizeRequest(lan, null, method, path, origin, authorization, queryToken, out _);

    /// <summary>
    /// Who a Wi-Fi request is. <see cref="LanAccess.Phone"/> with <paramref name="phone"/> set: a phone's own key, found by
    /// its hash (see <see cref="PhoneKeys.FindKey"/>); with <paramref name="phone"/> null: the old shared key, while
    /// <see cref="LanConfig.AcceptSharedKey"/> is on.
    /// </summary>
    internal static LanAccess AuthorizeRequest(LanConfig lan, PhoneKeys? phones, string method, PathString path, string origin,
        string? authorization, string? queryToken, out PhoneKey? phone)
    {
        phone = null;
        if (!lan.Enabled || origin != "" || !AllowedOverLan(path)) return LanAccess.Denied;
        if (phones?.Find(authorization) is { } own)
        {
            phone = own;
            return LanAccess.Phone;
        }
        // A hand-edited config can give both keys the same value. Every webhook sender then holds the phone key too,
        // and the agent cannot tell them apart, so that value is not trusted as a phone key until one of them changes.
        var sharedKey = string.Equals(lan.Token, lan.WebhookToken, StringComparison.Ordinal);
        if (lan.AcceptSharedKey && !sharedKey && !string.IsNullOrEmpty(lan.Token) && Matches(authorization, lan.Token)) return LanAccess.Phone;
        // the webhook key only sends: GET/DELETE /api/push with it is refused like any path it does not open
        if (CarriesWebhookKey(lan, method, path, authorization, queryToken)) return LanAccess.Webhook;
        if (IsPairingClaim(method, path)) return LanAccess.PairingClaim;
        return LanAccess.Denied;
    }

    public static IPAddress Any => IPAddress.Any;
}
