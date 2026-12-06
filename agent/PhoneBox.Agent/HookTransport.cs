using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>
/// How the coding-agent hooks reach this agent. Not plainly on 127.0.0.1:<c>port</c>: while PhoneBox is not running any
/// program of any user can listen there, and a hook would hand it the local key and the tool call, and take its answer
/// (allow, or a rewritten input) as the phone's. So a hook first makes sure it talks to this agent, before it sends
/// anything:
/// <list type="bullet">
/// <item>Linux and macOS: a Unix socket in a folder only this user can enter (<c>&lt;config folder&gt;/run</c>, 0700), served
/// by Kestrel, reached with <c>curl --unix-socket</c>. Another user can neither make nor open a file in that folder, so
/// whatever answers there is this user's own; nothing listens on a network port for it. Requests on it still carry the
/// key, and it serves only the hooks' endpoints (see <see cref="RequestGate"/>).</item>
/// <item>Windows, and hooks in WSL that reach the Windows agent (a Windows socket is out of reach from WSL's curl):
/// HTTPS on a loopback port of its own (<see cref="TlsPort"/>) with the agent's certificate, the one the phone already
/// pins (<see cref="Lan.Certificate"/>, owner-only in the config folder). The hook pins its public key
/// (<c>curl -k --pinnedpubkey sha256//…</c>: -k only skips the CA check, the pin is checked anyway, before curl sends or
/// receives anything). curl.exe in Windows supports that since 7.58.1 (Windows ships 8.x; the first 7.55.1 does not,
/// and then the hook fails and sends nothing). A program that takes the port has no private key to finish the handshake
/// with. A keyed challenge before the request (POST /api/local/hello) was the other way, but it needs a second
/// connection, so another program could take the port between the two; and cmd cannot compute an HMAC.</item>
/// </list>
/// The URL in each hook keeps the local port (<c>127.0.0.1:8765/api/hooks/…</c>): curl connects through the socket, or
/// with <c>--connect-to</c> to the TLS port, so a hook still names the PhoneBox it belongs to, which install, remove and
/// the migration of older hooks go by (<see cref="ClaudeHook.IsOurs"/>).
/// </summary>
/// <param name="Socket">The socket's path, or null where the hooks use TLS (Windows, or a socket that could not be made).</param>
/// <param name="TlsPort">The loopback HTTPS port the hooks use without a socket.</param>
/// <param name="Pin">base64(SHA-256(SubjectPublicKeyInfo)) of the agent's certificate, curl's sha256// form.</param>
public sealed record HookTransport(string? Socket, int TlsPort, string Pin)
{
    internal const string RunDirName = "run";

    /// <summary>The transport the hooks installed from this agent use; set once at start (null in tests that do not ask).</summary>
    internal static HookTransport? Current { get; set; }

    /// <summary>The socket's file name: a test instance on another port has its own.</summary>
    internal static string SocketName(int port) => port == 8765 ? "agent.sock" : $"agent-{port}.sock";

    /// <summary>
    /// Two ports above the local one (8765 → 8767; 8766 is the Wi-Fi port's default), one more when that is the Wi-Fi
    /// port: both listen on the loopback, so they must differ. A changed port reaches the hooks with the next start's
    /// migration.
    /// </summary>
    internal static int TlsPortFor(int port, int? lanPort)
    {
        var tls = port <= 65532 ? port + 2 : port - 2;
        if (tls == lanPort) tls = port <= 65532 ? tls + 1 : tls - 1;
        return tls;
    }

    /// <summary>What curl's --pinnedpubkey sha256// and the Pi extension compare: the hash of the certificate's public key.</summary>
    internal static string PinOf(X509Certificate2 cert) =>
        Convert.ToBase64String(SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));

    /// <summary>The same transport for a hook in a WSL distro, which cannot open a Windows socket.</summary>
    internal HookTransport WithoutSocket() => Socket is null ? this : this with { Socket = null };

    // curl.exe (Windows) never uses the socket: cmd, PowerShell and Git Bash hooks reach the Windows agent over TLS
    private bool UsesSocket(bool windows) => Socket is not null && !windows;

    /// <summary>The scheme of the hook's URL: plain HTTP through the socket, HTTPS to the TLS port.</summary>
    internal string Scheme(bool windows) => UsesSocket(windows) ? "http" : "https";

    /// <summary>
    /// curl's options that make the connection: through the socket, or TLS to <see cref="TlsPort"/>, for the URL that names
    /// the local port. The socket path is quoted for sh; the TLS options hold only digits and base64, the same in cmd,
    /// PowerShell and sh.
    /// </summary>
    internal string CurlArgs(int port, bool windows) => UsesSocket(windows)
        ? Marker(windows)
        : $"--connect-to 127.0.0.1:{port}" + Marker(windows);

    /// <summary>The part of <see cref="CurlArgs"/> that tells a hook of this transport (whatever its port) from an older one.</summary>
    internal string Marker(bool windows) => UsesSocket(windows)
        ? "--unix-socket " + LocalAuthHooks.ShQuote(Socket!)
        : $":127.0.0.1:{TlsPort} -k --pinnedpubkey sha256//{Pin}";

    /// <summary>
    /// The transport for this start: the socket where it can be made (not on Windows), TLS otherwise.
    /// <paramref name="problem"/> says why a socket could not be used (logged once the agent runs). Without a socket, a
    /// TLS port another program holds (or Windows reserves) is swapped for a free one, and <paramref name="moved"/> says
    /// so: any loopback port is as safe, since the pin, not the port, proves the agent, and the migration at start writes
    /// the hooks for it. The next ports up are tried first, so a port that stays taken gives the same replacement at
    /// every start and the hooks are not rewritten each time (Codex asks to trust a changed hook again).
    /// </summary>
    internal static HookTransport Choose(string configDir, int port, int? lanPort, X509Certificate2 cert, out string? problem,
        out string? moved, Func<int, string?>? portProblem = null)
    {
        problem = moved = null;
        var socket = OperatingSystem.IsWindows() ? null : PrepareSocket(configDir, port, out problem);
        var tls = TlsPortFor(port, lanPort);
        portProblem ??= p => Lan.PortProblem(p, System.Net.IPAddress.Loopback);
        if (socket is null && portProblem(tls) is { } taken)
        {
            var free = Enumerable.Range(1, 20).Select(i => tls + i)
                .FirstOrDefault(p => p <= 65535 && p != port && p != lanPort && portProblem(p) is null);
            if (free == 0) free = UsbLink.FreeLoopbackPort(); // twenty taken in a row: any free one
            moved = $"port {tls} is {taken}, so they use {free}";
            tls = free;
        }
        return new(socket, tls, PinOf(cert));
    }

    /// <summary>
    /// Why the hooks cannot reach this agent (no listener could be opened for them), for the settings page's hook status;
    /// null when they can. Set once at start.
    /// </summary>
    internal static string? Problem { get; set; }

    // sun_path holds 108 bytes on Linux and 104 on macOS, the closing NUL included
    private static int MaxSocketPath => OperatingSystem.IsMacOS() ? 104 : 108;

    /// <summary>
    /// The socket's path in a private run folder, ready for Kestrel to bind (a socket file left by a PhoneBox that did
    /// not stop cleanly is removed), or null with <paramref name="problem"/>: a path too long for a socket, a run folder
    /// this user does not own or that is not 0700, another program serving the socket, or a socket that cannot be made
    /// there (a full file system). That last one is tried here, so it means TLS instead, not a bind failure that stops the
    /// whole agent when Kestrel starts; <paramref name="bind"/> stands in for the try in tests.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static string? PrepareSocket(string configDir, int port, out string? problem, Action<string>? bind = null)
    {
        var dir = Path.Combine(configDir, RunDirName);
        var path = Path.Combine(dir, SocketName(port));
        if (Encoding.UTF8.GetByteCount(path) >= MaxSocketPath)
        {
            problem = $"{path} is too long for a Unix socket";
            return null;
        }
        if ((problem = PrivateDir(configDir, dir)) is not null) return null;
        if (Path.Exists(path))
        {
            if (Serves(path))
            {
                problem = $"another program serves {path}";
                return null;
            }
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = $"{path} could not be replaced: {ex.Message}";
                return null;
            }
        }
        try { (bind ?? TryBind)(path); }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            problem = $"no socket can be made at {path}: {ex.Message}";
            return null;
        }
        return path;
    }

    // binds the socket once and lets it go, leaving no file behind for Kestrel to trip over
    private static void TryBind(string path)
    {
        using (var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            s.Bind(new UnixDomainSocketEndPoint(path));
        File.Delete(path);
    }

    // something accepts connections on the socket (a stale file refuses them)
    private static bool Serves(string path)
    {
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(path));
            return true;
        }
        catch (SocketException) { return false; }
    }

    internal const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Makes <paramref name="dir"/> (in <paramref name="configDir"/>) when it is missing, then checks it is a folder (not
    /// a link), 0700, and this user's; null when it is, otherwise why not. Ownership without stat(): only a folder's owner
    /// may change its mode, so setting the mode it already has succeeds for this user's folder alone (and for root, who
    /// may do it anywhere: as root the config folder must not be writable by anyone else, so no one else made the run
    /// folder in it). A config folder others may write to without the sticky bit would let them put another folder in
    /// its place after these checks: one this user owns loses the group and other write bits first (a folder made under
    /// umask 002, Ubuntu's default, is group-writable), and the change succeeding shows it is this user's.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static string? PrivateDir(string configDir, string dir)
    {
        const UnixFileMode othersWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        try
        {
            var parent = File.GetUnixFileMode(configDir);
            var opened = false;
            if ((parent & othersWrite) != 0 && (parent & UnixFileMode.StickyBit) == 0)
            {
                try { File.SetUnixFileMode(configDir, parent & ~othersWrite); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return $"{configDir} can be written by other users and is not this user's to change";
                }
                parent = File.GetUnixFileMode(configDir);
                opened = true;
            }
            if ((parent & othersWrite) != 0 && ((parent & UnixFileMode.StickyBit) == 0 || IsRoot()))
                return $"{configDir} can be written by other users";
            var info = new DirectoryInfo(dir);
            if (info.LinkTarget is null && !info.Exists && !File.Exists(dir))
            {
                // made here: private from the start, and the umask cannot have left it wider
                Directory.CreateDirectory(dir, Private);
                File.SetUnixFileMode(dir, Private);
                info.Refresh();
            }
            // root changes any folder's mode, so the check below proves nothing for a run folder someone else could have
            // made while the config folder was open to them
            else if (opened && IsRoot()) return $"{dir} was there while {configDir} could be written by other users";
            if (info.LinkTarget is not null || !info.Exists) return $"{dir} is not a folder";
            if (File.GetUnixFileMode(dir) != Private) return $"{dir} is not private to its owner (0700)";
            File.SetUnixFileMode(dir, Private);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{dir} is not this user's: {ex.Message}";
        }
    }

    internal static bool IsRoot()
    {
        try { return geteuid() == 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    /// <summary>The socket itself owner-only too, once Kestrel made it: the folder already keeps everyone else out.</summary>
    internal static void RestrictSocket(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private const string ListenerItem = "PhoneBox.HookListener";

    /// <summary>
    /// Marks every connection of a hooks' listener (the socket, the TLS port), so <see cref="RequestGate"/> knows where a
    /// request came in by the listener itself, not by a port number (a socket has none) or an address. Kestrel does not
    /// hand a request its connection's end point, but it does hand it the connection's items.
    /// </summary>
    internal static void Mark(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listen) =>
        listen.Use(next => connection =>
        {
            connection.Items[ListenerItem] = true;
            return next(connection);
        });

    /// <summary>Whether a request came in on a listener marked by <see cref="Mark"/>.</summary>
    internal static bool OnHookListener(HttpContext ctx) =>
        ctx.Features.Get<Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature>()?.Items.ContainsKey(ListenerItem) == true;
}
