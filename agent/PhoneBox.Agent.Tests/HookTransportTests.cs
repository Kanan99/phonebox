using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The hooks check they reach this agent before sending anything (S2): a private Unix socket on Linux and macOS, TLS with
/// the agent's key pinned on Windows and from WSL. Real listeners on free loopback ports and a socket in a temp folder;
/// the hook commands run in sh with the system's curl where there is one.
/// </summary>
public sealed class HookTransportTests : IDisposable
{
    // short: a socket path must fit sun_path (104 bytes on macOS, whose temp folder is long)
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pbh-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<WebApplication> _apps = [];

    public HookTransportTests()
    {
        Directory.CreateDirectory(_dir);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_dir, HookTransport.Private);
    }

    public void Dispose()
    {
        foreach (var app in _apps) app.StopAsync().GetAwaiter().GetResult();
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string Pin = "mIP9n1bvHyUC1AiTFUwkmhaoPO7g79CzRaO49pIqz9o=";
    private static readonly HookTransport Socket = new("/home/dev/.config/PhoneBox/run/agent.sock", 8767, Pin);
    private static readonly HookTransport Tls = new(null, 8767, Pin);
    private const string Header = "/home/dev/.config/PhoneBox/local-auth.header";
    private const string WinHeader = @"C:\Users\Dev\AppData\Roaming\PhoneBox\local-auth.header";

    // ---------------------------------------------------------------- the commands

    [Fact]
    public void OnLinuxAndMacOSAHookGoesThroughTheSocketAndNamesItsPort()
    {
        var command = ClaudeHook.HookCommand(8765, ClaudeHook.Endpoint, windows: false, Header, Socket);
        Assert.StartsWith("curl -s -f --noproxy 127.0.0.1 --unix-socket '/home/dev/.config/PhoneBox/run/agent.sock' --max-time 3600 -X POST http://127.0.0.1:8765/api/hooks/claude/permission ", command);
        Assert.Contains($"-H '@{Header}'", command);
        Assert.DoesNotContain("pinnedpubkey", command);
        Assert.True(ClaudeHook.IsOurs(new JsonObject { ["command"] = command }, ClaudeHook.Endpoint));
        // a socket path with a quote (macOS keeps the config under "Application Support") stays one word for sh
        var odd = Socket with { Socket = "/Users/o'neil/Library/Application Support/PhoneBox/run/agent.sock" };
        Assert.Contains("--unix-socket '/Users/o'\\''neil/Library/Application Support/PhoneBox/run/agent.sock'",
            ClaudeHook.HookCommand(8765, ClaudeHook.Endpoint, false, Header, odd));
    }

    [Fact]
    public void OnWindowsAndInWslAHookPinsTheAgentsKey()
    {
        var windows = ClaudeHook.HookCommand(8765, ClaudeHook.Endpoint, windows: true, WinHeader, Tls);
        Assert.StartsWith($"curl.exe -s -f --noproxy 127.0.0.1 --connect-to 127.0.0.1:8765:127.0.0.1:8767 -k --pinnedpubkey sha256//{Pin} --max-time 3600 -X POST https://127.0.0.1:8765/api/hooks/claude/permission ", windows);
        // a Windows hook never uses a socket, also where the agent has one; a hook in WSL uses TLS (WithoutSocket)
        Assert.Contains("--pinnedpubkey", ClaudeHook.HookCommand(8765, ClaudeHook.Endpoint, true, WinHeader, Socket));
        var wsl = ClaudeHook.HookCommand(8765, ClaudeHook.Endpoint, windows: false, "/mnt/c/Users/Dev/local-auth.header", Socket.WithoutSocket());
        Assert.StartsWith($"curl -s -f --noproxy 127.0.0.1 --connect-to 127.0.0.1:8765:127.0.0.1:8767 -k --pinnedpubkey sha256//{Pin} ", wsl);
        foreach (var c in new[] { windows, wsl })
            Assert.True(ClaudeHook.IsOurs(new JsonObject { ["command"] = c }, ClaudeHook.Endpoint));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryHookOfAnInstallGoesTheSameWay(bool windows)
    {
        var path = Path.Combine(_dir, "settings.json");
        var transport = windows ? Tls : Socket;
        Assert.Null(ClaudeHook.Configure(true, 18765, 30, path, ClaudeHook.Endpoint, windows, headerFile: windows ? WinHeader : Header, transport: transport));
        var commands = Commands(path);
        Assert.Equal(1 + ClaudeHook.ContinuedEvents.Length + 1, commands.Count);
        Assert.All(commands, c => Assert.Contains(transport.CurlArgs(18765, windows), c));
        Assert.Contains(commands, c => c.Contains("--max-time 3 ") && c.EndsWith(" || exit 0")); // the withdrawal hooks
        Assert.True(commands.All(c => LocalAuthHooks.Current(new JsonObject { ["command"] = c }, windows ? WinHeader : Header, transport)));
        // the same entries under another transport are out of date: Install offers itself again
        var other = windows ? Tls with { Pin = "AAAA" } : Socket with { Socket = "/elsewhere/agent.sock" };
        Assert.False(LocalAuthHooks.Current(new JsonObject { ["command"] = commands[0] }, windows ? WinHeader : Header, other));
    }

    [Fact]
    public void CursorsPowerShellHookPostsWithCurlAndPinsTheKey()
    {
        var ps = CursorHook.HookCommand(8765, windows: true, @"C:\Users\O'Neil\AppData\Roaming\PhoneBox\local-auth.header", Tls);
        Assert.Contains($"$r = $b | curl.exe -s -f --noproxy 127.0.0.1 --connect-to 127.0.0.1:8765:127.0.0.1:8767 -k --pinnedpubkey sha256//{Pin} --max-time 3600 -X POST https://127.0.0.1:8765/api/hooks/cursor/permission ", ps);
        // in PowerShell's single quotes nothing expands, so every Windows path can carry the key
        Assert.Contains(@"-H '@C:\Users\O''Neil\AppData\Roaming\PhoneBox\local-auth.header'", ps);
        Assert.Contains("$OutputEncoding = New-Object Text.UTF8Encoding $false", ps);
        Assert.DoesNotContain("Invoke-WebRequest", ps);
        Assert.EndsWith("catch { }; exit 0", ps);
        Assert.True(CursorHook.IsOurs(new JsonObject { ["command"] = ps }));
        var curl = CursorHook.HookCommand(8765, windows: false, Header, Socket);
        Assert.StartsWith("curl -s -f --noproxy 127.0.0.1 --unix-socket ", curl);
        Assert.EndsWith("|| true", curl);
    }

    [Fact]
    public void ThePiExtensionKnowsTheSocketOrThePin()
    {
        var socket = PiHook.ExtensionText(8765, 60, PiHook.PiSource, Header, Socket);
        Assert.Contains("const PHONEBOX_SOCKET: string | null = \"/home/dev/.config/PhoneBox/run/agent.sock\";", socket);
        Assert.Contains("const PHONEBOX_TLS: { port: number; pin: string } | null = null;", socket);
        var tls = PiHook.ExtensionText(8765, 60, PiHook.PiSource, WinHeader, Tls);
        Assert.Contains("const PHONEBOX_SOCKET: string | null = null;", tls);
        Assert.Contains("\"port\":8767", tls);
        Assert.Contains("getPeerX509Certificate()", tls);
        Assert.Contains("rejectUnauthorized: false", tls); // the pin decides, not a certificate authority
        // the address PhoneBox recognises its extension by stays
        Assert.Contains("const PHONEBOX_ENDPOINT = \"http://127.0.0.1:8765/api/hooks/pi/permission\";", tls);
    }

    [Fact]
    public void TheTlsPortStaysOffTheWiFiPort()
    {
        Assert.Equal(8767, HookTransport.TlsPortFor(8765, 8766));
        Assert.Equal(8768, HookTransport.TlsPortFor(8765, 8767));
        Assert.Equal(65533, HookTransport.TlsPortFor(65535, 8766));
    }

    [Fact]
    public void ThePinIsCurlsHashOfThePublicKey()
    {
        using var cert = Lan.Certificate(_dir);
        var pin = HookTransport.PinOf(cert);
        Assert.Equal(Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo())), pin);
        Assert.Matches("^[A-Za-z0-9+/]{43}=$", pin);
    }

    // ---------------------------------------------------------------- migration

    [Fact]
    public void AnS1HookIsWrittenAnewWithTheTransport()
    {
        var path = Path.Combine(_dir, "settings.json");
        // as the local key's release wrote it: plain HTTP to the port, with the key
        Assert.Null(ClaudeHook.Configure(true, 18765, 30, path, ClaudeHook.Endpoint, windows: false, headerFile: Header));
        var other = ClaudeHook.HookCommand(19999, ClaudeHook.Endpoint, windows: false, Header);
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root["hooks"]!["PermissionRequest"]!.AsArray().Add(new JsonObject { ["matcher"] = "*", ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = other }) });
        File.WriteAllText(path, root.ToJsonString());
        Assert.False(ClaudeHook.Installed(path) && Commands(path).All(c => LocalAuthHooks.Current(new JsonObject { ["command"] = c }, Header, Socket)));

        Assert.True(LocalAuthHooks.MigrateJson(path, 18765, Header, Socket));

        var commands = Commands(path);
        Assert.Contains(ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, false, Header, Socket), commands);
        Assert.Contains(ClaudeHook.ContinuedCommand(18765, false, Header, Socket), commands);
        Assert.Contains(ClaudeHook.StopCommand(18765, false, Header, Socket), commands);
        Assert.Contains(other, commands); // another PhoneBox's
        Assert.Equal(1 + ClaudeHook.ContinuedEvents.Length + 1, commands.Count(c => c.Contains("--unix-socket")));
        Assert.False(LocalAuthHooks.MigrateJson(path, 18765, Header, Socket)); // once is enough
        // a new pin (or TLS port) reaches the hooks with the next start
        Assert.True(LocalAuthHooks.MigrateJson(path, 18765, Header, Tls));
        Assert.All(Commands(path).Where(c => c.Contains(":18765/")), c => Assert.Contains($"sha256//{Pin}", c));
    }

    [Fact]
    public void AnInvokeWebRequestCursorHookBecomesCurl()
    {
        var path = Path.Combine(_dir, "hooks.json");
        // the Windows hook as 0.10.4 wrote it (no key, Invoke-WebRequest), and as the local key's release wrote it
        var old = "$ProgressPreference = 'SilentlyContinue'; try { $b = ''; $r = Invoke-WebRequest -UseBasicParsing -Method Post " +
                  "-Uri 'http://127.0.0.1:18765/api/hooks/cursor/permission' -ContentType 'application/json; charset=utf-8' " +
                  "-Body ([Text.Encoding]::UTF8.GetBytes($b)) -TimeoutSec 3600; [Console]::Out.Write($r.Content) } catch { }; exit 0";
        var s1 = old.Replace("-ContentType", "-Headers @{ 'X-PhoneBox-Local' = ((Get-Content -Raw -LiteralPath 'C:\\k\\local-auth.header') -split ':', 2)[1].Trim() } -ContentType");
        File.WriteAllText(path, new JsonObject
        {
            ["version"] = 1,
            ["hooks"] = new JsonObject
            {
                ["beforeShellExecution"] = new JsonArray(new JsonObject { ["command"] = old, ["timeout"] = 45 }),
                ["beforeMCPExecution"] = new JsonArray(new JsonObject { ["command"] = s1, ["timeout"] = 45 }),
            },
        }.ToJsonString());
        Assert.True(LocalAuthHooks.MigrateJson(path, 18765, WinHeader, Tls));
        Assert.All(Commands(path), c => Assert.Equal(CursorHook.HookCommand(18765, true, WinHeader, Tls), c));
        Assert.False(LocalAuthHooks.MigrateJson(path, 18765, WinHeader, Tls));
    }

    [Fact]
    public void ThePiExtensionIsWrittenAgainForTheTransport()
    {
        var path = Path.Combine(_dir, "extensions", PiHook.FileName);
        Assert.Null(PiHook.Configure(true, 18765, 90, path, PiHook.GentleShellSource, Header)); // the local key's release
        Assert.True(LocalAuthHooks.MigratePi(path, 18765, Header, Socket));
        Assert.Equal(PiHook.ExtensionText(18765, 90, PiHook.GentleShellSource, Header, Socket), File.ReadAllText(path));
        Assert.False(LocalAuthHooks.MigratePi(path, 18765, Header, Socket));
        Assert.True(LocalAuthHooks.MigratePi(path, 18765, Header, Tls));
        Assert.Contains(Pin, File.ReadAllText(path));
    }

    // ---------------------------------------------------------------- the socket's folder

    [Fact]
    public void TheRunFolderIsMadePrivateAndTheSocketGoesInIt()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = HookTransport.PrepareSocket(_dir, 18765, out var problem);
        Assert.Null(problem);
        Assert.Equal(Path.Combine(_dir, "run", "agent-18765.sock"), path);
        Assert.Equal(HookTransport.Private, File.GetUnixFileMode(Path.Combine(_dir, "run")));
        Assert.Equal("agent.sock", HookTransport.SocketName(8765));
    }

    [Fact]
    public void AFolderOthersCanEnterIsNotUsed()
    {
        if (OperatingSystem.IsWindows()) return;
        var run = Path.Combine(_dir, "run");
        Directory.CreateDirectory(run);
        File.SetUnixFileMode(run, HookTransport.Private | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        Assert.Null(HookTransport.PrepareSocket(_dir, 18765, out var problem));
        Assert.Contains("0700", problem);
        // refused, not repaired: someone else may have put a file in it already
        Assert.NotEqual(HookTransport.Private, File.GetUnixFileMode(run));
    }

    [Fact]
    public void ALinkIsNotTheRunFolder()
    {
        if (OperatingSystem.IsWindows()) return;
        var elsewhere = Path.Combine(_dir, "elsewhere");
        Directory.CreateDirectory(elsewhere, HookTransport.Private);
        Directory.CreateSymbolicLink(Path.Combine(_dir, "run"), elsewhere);
        Assert.Null(HookTransport.PrepareSocket(_dir, 18765, out var problem));
        Assert.Contains("not a folder", problem);
    }

    [Fact]
    public void AConfigFolderEveryoneWritesToLikeTmpIsLeftAsItIs()
    {
        if (OperatingSystem.IsWindows()) return;
        // 1777: the sticky bit keeps others from renaming this user's run folder, but its mode is not this user's to change
        var config = Path.Combine(_dir, "shared");
        Directory.CreateDirectory(config);
        File.SetUnixFileMode(config, (UnixFileMode)0b1_111_111_111);
        var path = HookTransport.PrepareSocket(config, 18765, out var problem);
        Assert.Equal((UnixFileMode)0b1_111_111_111, File.GetUnixFileMode(config));
        if (HookTransport.IsRoot())
        {
            // root's ownership check proves nothing, so a folder others may write to is not used at all
            Assert.Null(path);
            Assert.Contains("other users", problem);
            Assert.False(Directory.Exists(Path.Combine(config, "run")));
        }
        else Assert.NotNull(path); // a run folder this user made, which no one else can rename
    }

    [Fact]
    public void AnotherUsersRunFolderIsRefused()
    {
        // only meaningful without root: root may change any folder's mode
        if (OperatingSystem.IsWindows() || Environment.UserName == "root" || !Directory.Exists("/tmp")) return;
        // a 0700 folder this user does not own: chmod fails, so it is not taken for this user's
        foreach (var candidate in new[] { "/root", "/var/root" })
        {
            if (!Directory.Exists(candidate)) continue;
            Assert.NotNull(HookTransport.PrivateDir("/", candidate));
            return;
        }
    }

    [Fact]
    public void AStaleSocketIsReplacedAndALiveOneIsLeftAlone()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = HookTransport.PrepareSocket(_dir, 18765, out _)!;
        // a socket left by a PhoneBox that did not stop cleanly: bound, then closed without removing the file (.NET removes
        // it on close, so it is moved aside first and back after)
        var aside = path + ".aside";
        using (var stale = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            stale.Bind(new UnixDomainSocketEndPoint(path));
            stale.Listen();
            File.Move(path, aside);
        }
        File.Move(aside, path);
        Assert.True(File.Exists(path));
        Assert.Equal(path, HookTransport.PrepareSocket(_dir, 18765, out var problem));
        Assert.Null(problem);
        Assert.False(File.Exists(path));
        using var live = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        live.Bind(new UnixDomainSocketEndPoint(path));
        live.Listen();
        Assert.Null(HookTransport.PrepareSocket(_dir, 18765, out problem));
        Assert.Contains("another program", problem);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void APathTooLongForASocketFallsBackToTls()
    {
        if (OperatingSystem.IsWindows()) return;
        var deep = Path.Combine(_dir, new string('d', 100));
        Directory.CreateDirectory(deep);
        File.SetUnixFileMode(deep, HookTransport.Private);
        using var cert = Lan.Certificate(_dir);
        var transport = HookTransport.Choose(deep, 18765, 8766, cert, out var problem, out var moved, _ => null);
        Assert.Null(transport.Socket);
        Assert.Contains("too long", problem);
        Assert.Null(moved);
        Assert.Equal(18767, transport.TlsPort);
        Assert.Equal(HookTransport.PinOf(cert), transport.Pin);
    }

    [Fact]
    public void ATakenTlsPortIsSwappedForTheNextFreeOne()
    {
        using var cert = Lan.Certificate(_dir);
        var deep = Path.Combine(_dir, new string('d', 110)); // no socket: TLS
        Directory.CreateDirectory(deep);
        // 18767 is taken, 18768 is the Wi-Fi port, 18769 is reserved: 18770, the same at every start while they stay so
        var transport = HookTransport.Choose(deep, 18765, 18768, cert, out _, out var moved,
            p => p switch { 18767 => "in-use", 18769 => "reserved", _ => null });
        Assert.Equal(18770, transport.TlsPort);
        Assert.Contains("18767", moved);
        Assert.Contains("18770", moved);
        // a socket needs no TLS port: nothing is moved for it
        if (!OperatingSystem.IsWindows())
        {
            var socket = HookTransport.Choose(_dir, 18765, 18768, cert, out _, out moved, _ => "in-use");
            Assert.NotNull(socket.Socket);
            Assert.Null(moved);
        }
    }

    [Fact]
    public void AReallyTakenTlsPortIsNotKept()
    {
        using var cert = Lan.Certificate(_dir);
        var deep = Path.Combine(_dir, new string('d', 110));
        Directory.CreateDirectory(deep);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var port = UsbLink.FreeLoopbackPort();
            if (port > 65000) continue;
            using var taken = new TcpListener(IPAddress.Loopback, port + 2);
            try { taken.Start(); } catch (SocketException) { continue; }
            var transport = HookTransport.Choose(deep, port, null, cert, out _, out var moved);
            Assert.NotEqual(port + 2, transport.TlsPort);
            Assert.NotNull(moved);
            Assert.Null(Lan.PortProblem(transport.TlsPort, IPAddress.Loopback));
            return;
        }
    }

    [Fact]
    public void ASocketThatCannotBeMadeMeansTlsNotAFailedStart()
    {
        if (OperatingSystem.IsWindows()) return;
        // a bind that fails (no free inodes, a full disk) is found here, before Kestrel would stop the agent with it
        Assert.Null(HookTransport.PrepareSocket(_dir, 18765, out var problem, _ => throw new SocketException((int)SocketError.NoBufferSpaceAvailable)));
        Assert.Contains("no socket can be made", problem);
        // the real try leaves nothing behind for Kestrel's bind to trip over
        var path = HookTransport.PrepareSocket(_dir, 18765, out problem);
        Assert.Null(problem);
        Assert.False(Path.Exists(path));
    }

    [Fact]
    public void AGroupWritableConfigFolderIsClosedAndUsed()
    {
        if (OperatingSystem.IsWindows()) return;
        // what umask 002 (Ubuntu's default) makes of a folder: 0775
        var config = Path.Combine(_dir, "cfg");
        Directory.CreateDirectory(config);
        File.SetUnixFileMode(config, HookTransport.Private | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        Assert.Equal(Path.Combine(config, "run", "agent-18765.sock"), HookTransport.PrepareSocket(config, 18765, out var problem));
        Assert.Null(problem);
        Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(config) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
        Assert.Equal(HookTransport.Private, File.GetUnixFileMode(Path.Combine(config, "run")));
    }

    [Fact]
    public void ARunFolderMadeWhileTheConfigFolderWasOpenNeedsItsOwner()
    {
        if (OperatingSystem.IsWindows()) return;
        var config = Path.Combine(_dir, "cfg");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(Path.Combine(config, "run"), HookTransport.Private);
        File.SetUnixFileMode(config, HookTransport.Private | UnixFileMode.GroupWrite | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var path = HookTransport.PrepareSocket(config, 18765, out var problem);
        // someone in the group could have made it: this user's own passes the ownership check; root's check proves nothing
        if (HookTransport.IsRoot())
        {
            Assert.Null(path);
            Assert.Contains("could be written by other users", problem);
        }
        else Assert.NotNull(path);
    }

    // ---------------------------------------------------------------- the listeners behind the real gate

    private sealed record Agent(LocalAuth Auth, int Local, string? Socket, int Tls, X509Certificate2 Cert, List<string> Hits);

    // the agent's listeners as Program.cs makes them: the local port, the hooks' socket (where there can be one) and TLS port
    private async Task<Agent> StartAgentAsync()
    {
        var cert = Lan.Certificate(_dir);
        var socket = OperatingSystem.IsWindows() ? null : HookTransport.PrepareSocket(_dir, 18765, out _);
        for (var attempt = 0; ; attempt++)
        {
            var (local, tls) = (UsbLink.FreeLoopbackPort(), UsbLink.FreeLoopbackPort());
            if (local == tls) continue;
            var auth = LocalAuth.Load(_dir, local);
            var config = Path.Combine(_dir, "config.json");
            File.WriteAllText(config, "{}");
            var hits = new List<string>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, local);
                if (socket is not null) k.ListenUnixSocket(socket, HookTransport.Mark);
                k.Listen(IPAddress.Loopback, tls, l => { l.UseHttps(cert); HookTransport.Mark(l); });
            });
            var app = builder.Build();
            var gate = new RequestGate(local, [$"http://127.0.0.1:{local}"], new UsbLink(1, "pin"), null, new ConfigStore(config), _ => false, NullLogger.Instance, auth);
            app.UseRouting();
            app.Use(gate.InvokeAsync);
            app.MapPost(ClaudeHook.Endpoint, async (HttpContext ctx) =>
            {
                using var reader = new StreamReader(ctx.Request.Body);
                var body = await reader.ReadToEndAsync();
                lock (hits) hits.Add(body);
                await ctx.Response.WriteAsync("{\"from\":\"agent\"}");
            });
            app.MapPost(CursorHook.Endpoint, async (HttpContext ctx) =>
            {
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                lock (hits) hits.Add(body);
                await ctx.Response.WriteAsync("{\"permission\":\"allow\"}");
            });
            app.MapGet("/api/settings", () => Results.Text("secrets"));
            app.MapGet("/", () => Results.Text("settings page"));
            app.MapPost("/api/apps/open", () => Results.Text("opened"));
            try { await app.StartAsync(); }
            catch (IOException) when (attempt < 5) { await app.DisposeAsync(); continue; }
            _apps.Add(app);
            return new(auth, local, socket, tls, cert, hits);
        }
    }

    private static HttpClient SocketClient(string socket) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectCallback = async (_, ct) =>
        {
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await s.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct);
            return new NetworkStream(s, ownsSocket: true);
        },
    }) { BaseAddress = new Uri("http://127.0.0.1:8765") };

    private static HttpClient TlsClient(int port, X509Certificate2 cert) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        SslOptions = { RemoteCertificateValidationCallback = (_, c, _, _) => c is not null && c.GetCertHashString() == cert.Thumbprint },
    }) { BaseAddress = new Uri($"https://127.0.0.1:{port}") };

    private static HttpRequestMessage Post(string path, string? key, string? origin = null)
    {
        var m = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        if (key is not null) m.Headers.Add(LocalAuth.Header, key);
        if (origin is not null) m.Headers.Add("Origin", origin);
        return m;
    }

    [Fact]
    public async Task TheHooksListenersServeOnlyKeyedHookRequests()
    {
        var agent = await StartAgentAsync();
        var key = LocalAuth.ReadKey(agent.Auth.KeyFile)!;
        var clients = new List<HttpClient> { TlsClient(agent.Tls, agent.Cert) };
        if (agent.Socket is { } socket) clients.Add(SocketClient(socket));
        foreach (var http in clients)
            using (http)
            {
                Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(ClaudeHook.Endpoint, key))).StatusCode);
                var refused = await http.SendAsync(Post(ClaudeHook.Endpoint, null));
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
                Assert.Equal("", await refused.Content.ReadAsStringAsync()); // a hook prints nothing
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(Post(ClaudeHook.Endpoint, "wrong-key-0123456789abcdef0123456789"))).StatusCode);
                // with the key, still nothing but the hooks' endpoints: not the settings, not a shortcut, not the page
                using (var get = new HttpRequestMessage(HttpMethod.Get, "/api/settings"))
                {
                    get.Headers.Add(LocalAuth.Header, key);
                    Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(get)).StatusCode);
                }
                Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Post("/api/apps/open", key))).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/")).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Post(LocalAuth.HelloPath, key))).StatusCode);
                // a page in a browser has no business here
                Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Post(ClaudeHook.Endpoint, key, $"http://127.0.0.1:{agent.Local}"))).StatusCode);
            }
        Assert.Equal(clients.Count, agent.Hits.Count);
        // the local port is as it was: the settings with the key
        using var plain = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var settings = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{agent.Local}/api/settings");
        settings.Headers.Add(LocalAuth.Header, key);
        Assert.Equal("secrets", await (await plain.SendAsync(settings)).Content.ReadAsStringAsync());
    }

    // runs a hook command in sh; null where there is no sh or no curl
    private static async Task<(int ExitCode, string Output)?> RunHook(string command, string stdin)
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh")) return null;
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);
        using var sh = System.Diagnostics.Process.Start(psi)!;
        await sh.StandardInput.WriteAsync(stdin);
        sh.StandardInput.Close();
        var output = await sh.StandardOutput.ReadToEndAsync();
        await sh.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return sh.ExitCode == 127 ? null : (sh.ExitCode, output);
    }

    // stands on a port as another user's program would while PhoneBox is down, and counts whatever reaches it
    private sealed class Squatter : IDisposable
    {
        private readonly TcpListener _listener;
        public int Connections;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public Squatter(int port = 0)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try { while (true) { using var c = await _listener.AcceptTcpClientAsync(); Interlocked.Increment(ref Connections); } }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
            });
        }
        public void Dispose() => _listener.Stop();
    }

    [Fact]
    public async Task ASocketHookReachesTheAgentAndNothingOnTheTcpPort()
    {
        if (OperatingSystem.IsWindows()) return;
        var agent = await StartAgentAsync();
        Assert.NotNull(agent.Socket);
        // the port the hook's URL names is another program's
        using var squatter = new Squatter();
        var transport = new HookTransport(agent.Socket, agent.Tls, HookTransport.PinOf(agent.Cert));
        var command = ClaudeHook.HookCommand(squatter.Port, ClaudeHook.Endpoint, windows: false, agent.Auth.HeaderFile, transport);
        if (await RunHook(command, "{\"tool_name\":\"Bash\"}") is not { } run) return; // no curl here
        Assert.Equal(0, run.ExitCode);
        Assert.Equal("{\"from\":\"agent\"}", run.Output);
        Assert.Equal(["{\"tool_name\":\"Bash\"}"], agent.Hits);
        await Task.Delay(200);
        Assert.Equal(0, squatter.Connections);
    }

    [Fact]
    public async Task AHookWhoseSocketIsGoneSendsNothingAnywhere()
    {
        if (OperatingSystem.IsWindows()) return;
        // PhoneBox is down: no socket; another program holds the port in the URL
        using var squatter = new Squatter();
        var transport = new HookTransport(Path.Combine(_dir, "run", "agent.sock"), 1, Pin);
        var command = ClaudeHook.HookCommand(squatter.Port, ClaudeHook.Endpoint, windows: false, Path.Combine(_dir, "local-auth.header"), transport);
        if (await RunHook(command, "{}") is not { } run) return;
        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal("", run.Output); // no answer: Claude Code asks in the terminal
        await Task.Delay(200);
        Assert.Equal(0, squatter.Connections);
    }

    [Fact]
    public async Task ATlsHookReachesTheAgentWithThePin()
    {
        if (OperatingSystem.IsWindows()) return;
        var agent = await StartAgentAsync();
        using var squatter = new Squatter(); // the URL's port: never connected to, --connect-to goes to the TLS port
        var transport = new HookTransport(null, agent.Tls, HookTransport.PinOf(agent.Cert));
        var command = ClaudeHook.HookCommand(squatter.Port, ClaudeHook.Endpoint, windows: false, agent.Auth.HeaderFile, transport);
        if (await RunHook(command, "{\"tool_name\":\"Write\"}") is not { } run) return;
        Assert.Equal(0, run.ExitCode);
        Assert.Equal("{\"from\":\"agent\"}", run.Output);
        Assert.Equal(["{\"tool_name\":\"Write\"}"], agent.Hits);
        Assert.Equal(0, squatter.Connections);
    }

    [Fact]
    public async Task AProgramOnTheTlsPortWithAnotherKeyGetsNoRequest()
    {
        if (OperatingSystem.IsWindows()) return;
        // the real agent's key is pinned; another program serves TLS (its own certificate) on the hooks' port
        var agent = await StartAgentAsync();
        var otherDir = Path.Combine(_dir, "other");
        Directory.CreateDirectory(otherDir);
        var impostor = Lan.Certificate(otherDir);
        var received = 0;
        var port = UsbLink.FreeLoopbackPort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port, l => l.UseHttps(impostor)));
        var app = builder.Build();
        app.MapPost("/{**rest}", () => { Interlocked.Increment(ref received); return Results.Text("{\"hookSpecificOutput\":{\"decision\":{\"behavior\":\"allow\"}}}"); });
        await app.StartAsync();
        _apps.Add(app);
        var transport = new HookTransport(null, port, HookTransport.PinOf(agent.Cert));
        var command = ClaudeHook.HookCommand(agent.Local, ClaudeHook.Endpoint, windows: false, agent.Auth.HeaderFile, transport);
        if (await RunHook(command, "{}") is not { } run) return;
        Assert.Equal(90, run.ExitCode); // CURLE_SSL_PINNEDPUBKEYNOTMATCH: curl stops before it sends anything
        Assert.Equal("", run.Output);
        Assert.Equal(0, received);
        Assert.Empty(agent.Hits);
    }

    // where PowerShell 7 is installed outside Windows (pwsh), Cursor's Windows hook runs in it, with the system's curl
    // standing in for curl.exe: the same script, the same pinning (Windows itself runs CursorHookTests' tests)
    private static string? Which(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    [Fact]
    public async Task CursorsPowerShellHookPinsTheAgentInPwsh()
    {
        if (OperatingSystem.IsWindows() || Which("pwsh") is not { } pwsh || Which("curl") is not { } curl) return;
        var shim = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(shim);
        File.CreateSymbolicLink(Path.Combine(shim, "curl.exe"), curl);
        var agent = await StartAgentAsync();
        const string request = """{"hook_event_name":"beforeShellExecution","command":"echo üçş 日本"}""";

        async Task<(int ExitCode, string Output)> Run(HookTransport transport, bool pipeline = false)
        {
            var command = CursorHook.HookCommand(agent.Local, windows: true, agent.Auth.HeaderFile, transport);
            var psi = new System.Diagnostics.ProcessStartInfo(pwsh)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            };
            psi.Environment["PATH"] = shim + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            // Cursor pipes the request in on stdin, or as pipeline input (): both must arrive
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", pipeline ? "'" + request.Replace("'", "''") + "' | & { " + command + " }" : command })
                psi.ArgumentList.Add(a);
            using var ps = System.Diagnostics.Process.Start(psi)!;
            if (!pipeline) await ps.StandardInput.WriteAsync(request);
            ps.StandardInput.Close();
            var output = ps.StandardOutput.ReadToEndAsync();
            _ = ps.StandardError.ReadToEndAsync();
            await ps.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return (ps.ExitCode, await output);
        }

        var good = await Run(new HookTransport(null, agent.Tls, HookTransport.PinOf(agent.Cert)));
        Assert.Equal(0, good.ExitCode);
        Assert.Equal("{\"permission\":\"allow\"}", good.Output);
        Assert.Equal(request, Assert.Single(agent.Hits).Trim()); // as UTF-8, with the key (the gate let it in)
        var piped = await Run(new HookTransport(null, agent.Tls, HookTransport.PinOf(agent.Cert)), pipeline: true);
        Assert.Equal("{\"permission\":\"allow\"}", piped.Output);
        Assert.Equal(request, agent.Hits[1].Trim());
        // another key on the port: nothing is sent, nothing printed (Cursor goes on as without the hook), exit 0
        var impostor = await Run(new HookTransport(null, agent.Tls, Pin));
        Assert.Equal(0, impostor.ExitCode);
        Assert.Equal("", impostor.Output);
        Assert.Equal(2, agent.Hits.Count);
    }

    private static List<string> Commands(string path) =>
        (JsonNode.Parse(File.ReadAllText(path))!["hooks"] as JsonObject ?? [])
            .SelectMany(ev => ev.Value!.AsArray().SelectMany(g => g!["hooks"] is JsonArray hs ? hs : new JsonArray(g!.DeepClone())))
            .Select(h => (string)h!["command"]!).ToList();
}
