using System.Text.Json.Nodes;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The local port's key (LocalAuth): the files it keeps, the cookie a browser gets, and the coding-agent hooks that send
/// it, including the hooks an earlier version installed without it.
/// </summary>
public sealed class LocalAuthTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phonebox-local-auth-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ---- the key files ----

    [Fact]
    public void TheKeyIsMadeOwnerOnlyAndKeptAcrossRestarts()
    {
        var first = LocalAuth.Load(_dir, 8765);
        Assert.Equal(Path.Combine(_dir, LocalAuth.KeyFileName), first.KeyFile);
        var key = LocalAuth.ReadKey(first.KeyFile);
        Assert.NotNull(key);
        Assert.Equal(43, key.Length); // 32 random bytes, base64url
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(first.KeyFile));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(first.HeaderFile));
        }
        // the header file is one line for curl -H @file
        Assert.Equal(Path.Combine(_dir, LocalAuth.HeaderFileName), first.HeaderFile);
        Assert.Equal($"X-PhoneBox-Local: {key}\n", File.ReadAllText(first.HeaderFile));

        var again = LocalAuth.Load(_dir, 8765);
        Assert.Equal(key, LocalAuth.ReadKey(again.KeyFile));
    }

    [Fact]
    public void ARestartEndsEveryBrowserSession()
    {
        // a file an earlier build kept sessions in is removed at start
        var old = Path.Combine(_dir, LocalAuth.SessionsFileName);
        File.WriteAllText(old, "{}");
        var first = LocalAuth.Load(_dir, 8765);
        Assert.False(File.Exists(old));
        var session = first.NewSession();
        Assert.DoesNotContain(LocalAuth.ReadKey(first.KeyFile)!, session);
        Assert.True(first.SessionValid(session));
        // the agent started again on the same folder: a page served meanwhile by another program on the port could have
        // read the token, so it is worth nothing now
        var again = LocalAuth.Load(_dir, 8765);
        Assert.False(again.SessionValid(session));
        Assert.False(again.ImageCookieValid(session));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*session*"));
    }

    [Fact]
    public void SessionsEndAfterAYearUnusedAndWhenAllBrowsersSignOut()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var auth = LocalAuth.Load(_dir, 8765, () => now);
        var a = auth.NewSession();
        var b = auth.NewSession();
        Assert.True(auth.SessionValid(a));
        Assert.False(auth.SessionValid("made-up"));
        // b is used once more a day later: the use is written down
        now = now.AddDays(1);
        Assert.True(auth.SessionValid(b));
        // a year without use ends a; b was used since
        now = now.AddDays(365);
        Assert.False(auth.SessionValid(a));
        Assert.True(auth.SessionValid(b));
        // signing out all browsers ends b too
        auth.EndAllSessions();
        Assert.False(auth.SessionValid(b));
    }

    [Fact]
    public void AtMostTwentyBrowsersStaySignedInAndTheLeastRecentlyUsedGoes()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var auth = LocalAuth.Load(_dir, 8765, () => now);
        var sessions = new List<string>();
        for (var i = 0; i < LocalAuth.MaxSessions; i++) { sessions.Add(auth.NewSession()); now = now.AddSeconds(1); }
        Assert.True(auth.SessionValid(sessions[0])); // the oldest, just used
        now = now.AddSeconds(1);
        var newest = auth.NewSession();
        Assert.Equal(LocalAuth.MaxSessions, auth.Sessions);
        Assert.True(auth.SessionValid(newest));
        Assert.True(auth.SessionValid(sessions[0]));
        Assert.False(auth.SessionValid(sessions[1]));
    }

    [Fact]
    public void TheLoginLinkReachesTheBrowserThroughAnOwnerOnlyPageNotItsCommandLine()
    {
        var auth = LocalAuth.Load(_dir, 8765);
        string? opened = null;
        auth.OpenSettings(path => opened = path);
        Assert.NotNull(opened);
        // what goes on the browser's command line is the page's path, never a code
        Assert.DoesNotContain("k=", opened);
        Assert.StartsWith(_dir, opened);
        var page = File.ReadAllText(opened);
        Assert.Matches(@"location\.replace\(""http://127\.0\.0\.1:8765/\?k=\d+\.[A-Za-z0-9_-]+""\)", page);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(opened));
        // a page left behind (another process wrote it and ended) is removed at the next start, a fresh one stays
        File.SetLastWriteTimeUtc(opened, DateTime.UtcNow - LocalAuth.OpenFileLifetime - TimeSpan.FromSeconds(5));
        var fresh = LocalAuth.WriteOpenFile(_dir, "http://127.0.0.1:8765/?k=1.x");
        LocalAuth.Load(_dir, 8765);
        Assert.False(File.Exists(opened));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void AnotherConfigFolderHasAnotherKeyAndCookie()
    {
        var a = LocalAuth.Load(Path.Combine(_dir, "a"), 8765);
        var b = LocalAuth.Load(Path.Combine(_dir, "b"), 18765);
        Assert.NotEqual(LocalAuth.ReadKey(a.KeyFile), LocalAuth.ReadKey(b.KeyFile));
        Assert.False(b.SessionValid(a.NewSession()));
        // cookies are per host, not per port: another instance's image cookie must not replace this one's
        Assert.Equal("pb_img", a.ImageCookieName);
        Assert.Equal("pb_img_18765", b.ImageCookieName);
    }

    [Fact]
    public void ADamagedKeyFileIsReplacedAndTheHeaderFileFollows()
    {
        File.WriteAllText(Path.Combine(_dir, LocalAuth.KeyFileName), "short");
        File.WriteAllText(Path.Combine(_dir, LocalAuth.HeaderFileName), "X-PhoneBox-Local: old");
        var auth = LocalAuth.Load(_dir, 8765);
        var key = LocalAuth.ReadKey(auth.KeyFile);
        Assert.NotNull(key);
        Assert.NotEqual("short", key);
        Assert.Equal($"X-PhoneBox-Local: {key}\n", File.ReadAllText(auth.HeaderFile));
    }

    [Fact]
    public void ALoginCodeFromAnotherProcessIsAcceptedOnce()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var auth = LocalAuth.Load(_dir, 8765, () => now);
        // the second instance only reads the key file and signs with it
        var code = LocalAuth.LoginCode(LocalAuth.ReadKey(auth.KeyFile)!, now.AddSeconds(-30));
        Assert.True(auth.Redeem(code));
        Assert.False(auth.Redeem(code));
        Assert.False(auth.Redeem(LocalAuth.LoginCode(LocalAuth.ReadKey(auth.KeyFile)!, now.AddMinutes(5)))); // from the future
        Assert.False(auth.Redeem(LocalAuth.LoginCode(LocalAuth.ReadKey(auth.KeyFile)!, now.AddMinutes(-11)))); // too old
        Assert.False(auth.Redeem(null));
        Assert.False(auth.Redeem("12.34.56"));
    }

    [Fact]
    public void ATypedKeyMayCarryTheFilesNewline()
    {
        var auth = LocalAuth.Load(_dir, 8765);
        var key = File.ReadAllText(auth.KeyFile);
        Assert.EndsWith("\n", key);
        Assert.True(auth.KeyMatches(key));
        Assert.False(auth.KeyMatches(key.Trim()[..^1]));
        Assert.False(auth.KeyMatches(null));
    }

    [Theory]
    [InlineData(@"C:\Users\Dev\AppData\Roaming\PhoneBox\local-auth.header", "/mnt/c/Users/Dev/AppData/Roaming/PhoneBox/local-auth.header")]
    [InlineData(@"D:\test folder\local-auth.header", "/mnt/d/test folder/local-auth.header")]
    [InlineData("/home/dev/.config/PhoneBox/local-auth.header", null)]
    [InlineData(@"\\server\share\local-auth.header", null)]
    [InlineData(null, null)]
    public void AHookInWslReadsTheKeyThroughItsDriveMount(string? windows, string? wsl) =>
        Assert.Equal(wsl, LocalAuthHooks.WslPath(windows));

    // ---- the hooks send it ----

    [Fact]
    public async Task ACurlHookSendsTheKeyFromAFileWithAnAwkwardPath()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh")) return;
        // a space and a quote in the folder (macOS keeps it under "Application Support")
        var auth = LocalAuth.Load(Path.Combine(_dir, "it's Application Support"), 8765);
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        string? received = null;
        var serve = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            received = ctx.Request.Headers[LocalAuth.Header];
            ctx.Response.Close();
        });
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(ClaudeHook.HookCommand(port, ClaudeHook.Endpoint, windows: false, auth.HeaderFile));
        System.Diagnostics.Process? started;
        try { started = System.Diagnostics.Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception) { return; }
        if (started is not { } sh) return;
        using (sh)
        {
            await sh.StandardInput.WriteAsync("{}");
            sh.StandardInput.Close();
            await sh.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (sh.ExitCode == 127) return; // no curl here
        }
        await serve.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LocalAuth.ReadKey(auth.KeyFile), received);
    }

    [Fact]
    public void WhatASessionHasOpenEndsWithIt()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var auth = LocalAuth.Load(_dir, 8765, () => now);
        var hash = (string t) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(t)));
        var first = auth.NewSession();
        var end = auth.EndOf(hash(first));
        Assert.False(end.IsCancellationRequested);
        // pushed out by newer browsers
        for (var i = 0; i < LocalAuth.MaxSessions; i++) { now = now.AddSeconds(1); auth.NewSession(); }
        Assert.True(end.IsCancellationRequested);
        // signed out
        var other = auth.EndOf(hash(auth.NewSession()));
        auth.EndAllSessions();
        Assert.True(other.IsCancellationRequested);
        // a year unused
        var idle = auth.NewSession();
        var idleEnd = auth.EndOf(hash(idle));
        now = now.AddDays(366);
        Assert.False(auth.SessionValid(idle));
        Assert.True(idleEnd.IsCancellationRequested);
        Assert.True(auth.EndOf("0000").IsCancellationRequested); // no such session
    }

    [Fact]
    public void ALoginLinksCodeIsTradedOnceWithinThirtySeconds()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var auth = LocalAuth.Load(_dir, 8765, () => now);
        var code = auth.NewExchange();
        Assert.Matches("^[A-Za-z0-9_-]{43}$", code);
        Assert.True(auth.RedeemExchange(code));
        Assert.False(auth.RedeemExchange(code));
        var late = auth.NewExchange();
        now = now + LocalAuth.ExchangeLifetime + TimeSpan.FromSeconds(1);
        Assert.False(auth.RedeemExchange(late));
        Assert.False(auth.RedeemExchange(null));
    }

    [Fact]
    public void TheImageCookieBelongsToItsSession()
    {
        var auth = LocalAuth.Load(_dir, 8765);
        Assert.False(auth.ImageCookieValid("made-up"));
        Assert.False(auth.ImageCookieValid(auth.NewSession())); // a session token is not an image cookie
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheLinuxNoticeNamesTheKeyFileButNeverACode(bool terminal)
    {
        var text = LocalAuth.LinuxNotice("/home/dev/.config/PhoneBox/local-key", terminal);
        Assert.Contains("/home/dev/.config/PhoneBox/local-key", text);
        Assert.DoesNotContain("k=", text);
        Assert.DoesNotContain("http", text);
    }

    [Fact]
    public void TheCodexRetrustNoteIsKeptUntilAnswered()
    {
        var flag = Path.Combine(_dir, "codex-hook-retrust");
        CodexHook.SetRetrust(true, flag);
        Assert.True(File.Exists(flag));
        CodexHook.SetRetrust(false, flag);
        Assert.False(File.Exists(flag));
        CodexHook.SetRetrust(false, flag); // nothing to remove: no error
    }

    [Theory]
    [InlineData(@"C:\Users\Jo$hn\AppData\Roaming\PhoneBox\local-auth.header")]
    [InlineData(@"C:\Users\a`id`b\AppData\Roaming\PhoneBox\local-auth.header")]
    [InlineData(@"C:\Users\%USERNAME%\AppData\Roaming\PhoneBox\local-auth.header")]
    public void AWindowsPathTheShellsWouldChangeIsNotPutInACurlHook(string header)
    {
        Assert.Null(LocalAuthHooks.CurlArg(header, windows: true));
        var command = ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows: true, header);
        Assert.DoesNotContain("local-auth.header", command);
        Assert.Equal(ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows: true), command);
        // such an entry cannot be made any newer, so it does not keep asking for Install
        Assert.True(LocalAuthHooks.Current(new JsonObject { ["command"] = command }, header));
        // in sh (WSL, Linux, macOS) single quotes keep them as they are
        Assert.Equal("-H '@/mnt/c/Jo$hn`x`%A%/local-auth.header'", LocalAuthHooks.CurlArg("/mnt/c/Jo$hn`x`%A%/local-auth.header", windows: false));
    }

    [Fact]
    public void PowerShellDoublesEveryKindOfSingleQuote()
    {
        var arg = LocalAuthHooks.PowerShellQuote("@C:\\Users\\O'Neil \u2018x\u2019 \u201Ay\u201B\\$x%A%\\local-auth.header");
        Assert.Equal("'@C:\\Users\\O''Neil \u2018\u2018x\u2019\u2019 \u201A\u201Ay\u201B\u201B\\$x%A%\\local-auth.header'", arg);
    }

    [Fact]
    public void AnEntryFromBeforeTheKeyIsNotCurrent()
    {
        const string header = "/home/dev/.config/PhoneBox/local-auth.header";
        Assert.False(LocalAuthHooks.Current(new JsonObject { ["command"] = ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, false) }, header));
        Assert.True(LocalAuthHooks.Current(new JsonObject { ["command"] = ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, false, header) }, header));
        Assert.True(LocalAuthHooks.Current(new JsonObject { ["command"] = ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, false) }, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryClaudeHookCommandNamesTheHeaderFileAndStaysOurs(bool windows)
    {
        var path = Path.Combine(_dir, "settings.json");
        var header = windows ? @"C:\Users\Dev\AppData\Roaming\PhoneBox\local-auth.header" : "/home/dev/.config/PhoneBox/local-auth.header";
        Assert.Null(ClaudeHook.Configure(true, 18765, 30, path, ClaudeHook.Endpoint, windows, headerFile: header));
        var commands = Commands(path);
        Assert.Equal(1 + ClaudeHook.ContinuedEvents.Length + 1, commands.Count);
        var arg = windows ? $"-H \"@{header}\"" : $"-H '@{header}'";
        Assert.All(commands, c => Assert.Contains(arg, c));
        Assert.True(ClaudeHook.Installed(path));
        // the old form (no key) is still PhoneBox's: Remove and a new Install find it
        var old = new JsonObject { ["command"] = ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows) };
        var current = new JsonObject { ["command"] = ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows, header) };
        Assert.True(ClaudeHook.IsOurs(old, ClaudeHook.Endpoint));
        Assert.True(ClaudeHook.IsOurs(current, ClaudeHook.Endpoint));
        Assert.Null(ClaudeHook.Configure(false, 18765, 30, path, ClaudeHook.Endpoint, windows));
        Assert.False(File.Exists(path) && Commands(path).Count > 0);
    }

    private static List<string> Commands(string path) =>
        (JsonNode.Parse(File.ReadAllText(path))!["hooks"] as JsonObject ?? [])
            .SelectMany(ev => ev.Value!.AsArray().SelectMany(g => g!["hooks"] is JsonArray hs ? hs : new JsonArray(g!.DeepClone())))
            .Select(h => (string)h!["command"]!).ToList();

    // ---- hooks installed before the key ----

    [Fact]
    public void AnOldClaudeHookGetsTheKeyAndNothingElseChanges()
    {
        var path = Path.Combine(_dir, "settings.json");
        const string header = "/home/dev/.config/PhoneBox/local-auth.header";
        Assert.Null(ClaudeHook.Configure(true, 18765, 30, path, ClaudeHook.Endpoint, windows: false));
        // the user's own hook, and another PhoneBox's (a test instance on another port)
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root["model"] = "opus";
        var permission = root["hooks"]!["PermissionRequest"]!.AsArray();
        permission.Add(new JsonObject { ["matcher"] = "Bash", ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "echo mine" }) });
        var otherInstance = ClaudeHook.HookCommand(19999, ClaudeHook.Endpoint, windows: false);
        permission.Add(new JsonObject { ["matcher"] = "*", ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = otherInstance }) });
        File.WriteAllText(path, root.ToJsonString());

        Assert.True(LocalAuthHooks.MigrateJson(path, 18765, header));

        var after = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal("opus", (string)after["model"]!);
        var commands = Commands(path);
        Assert.Contains(ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows: false, header), commands); // as a fresh install writes it
        Assert.Contains("echo mine", commands);
        Assert.Contains(otherInstance, commands);
        Assert.Equal(1 + ClaudeHook.ContinuedEvents.Length + 1, commands.Count(c => c.Contains("127.0.0.1:18765") && c.Contains($"-H '@{header}'")));
        Assert.True(ClaudeHook.Installed(path));
        Assert.True(File.Exists(path + ".phonebox.bak"));
        // the timeouts and the order of the groups stay
        Assert.Equal(45, (int)after["hooks"]!["PermissionRequest"]![0]!["hooks"]![0]!["timeout"]!);
        Assert.Equal("Bash", (string)after["hooks"]!["PermissionRequest"]![1]!["matcher"]!);
        // once is enough
        var text = File.ReadAllText(path);
        Assert.False(LocalAuthHooks.MigrateJson(path, 18765, header));
        Assert.Equal(text, File.ReadAllText(path));
    }

    [Fact]
    public void AnOldCommandLearnsToFailOnARefusal()
    {
        const string url = "http://127.0.0.1:18765" + ClaudeHook.Endpoint;
        // as 0.10.4 wrote them: no -f, so a 401's body was printed as the hook's answer
        var old = "curl -s --noproxy 127.0.0.1 --max-time 3600 -X POST " + url + " -H \"Content-Type: application/json\" --data-binary \"@-\"";
        var upgraded = LocalAuthHooks.Upgrade(old, 18765, ClaudeHook.Endpoint, "/k/local-auth.header");
        Assert.Equal(ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows: false, "/k/local-auth.header"), upgraded);
        Assert.StartsWith("curl -s -f ", upgraded);
        Assert.Null(LocalAuthHooks.Upgrade(upgraded!, 18765, ClaudeHook.Endpoint, "/k/local-auth.header"));
        // a Windows path the shells would change: only -f is added
        var windows = old.Replace("curl -s", "curl.exe -s");
        Assert.Equal(ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows: true),
            LocalAuthHooks.Upgrade(windows, 18765, ClaudeHook.Endpoint, @"C:\Users\Jo$hn\local-auth.header"));
    }

    [Fact]
    public void AMovedHeaderFileReplacesTheOldOne()
    {
        const string url = "http://127.0.0.1:18765" + ClaudeHook.Endpoint;
        var before = ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows: false, "/old/it's here/local-auth.header");
        Assert.Equal(ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows: false, "/new/local-auth.header"),
            LocalAuthHooks.Upgrade(before, 18765, ClaudeHook.Endpoint, "/new/local-auth.header"));
        var windows = ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows: true, @"C:\old\local-auth.header");
        Assert.Equal(ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, windows: true, @"C:\new\local-auth.header"),
            LocalAuthHooks.Upgrade(windows, 18765, ClaudeHook.Endpoint, @"C:\new\local-auth.header"));
        Assert.Null(LocalAuthHooks.Upgrade(ClaudeHook.HookCommand(18765, ClaudeHook.Endpoint, false, "/new/local-auth.header"), 18765, ClaudeHook.Endpoint, "/new/local-auth.header"));
        // not a command this knows: left alone
        Assert.Null(LocalAuthHooks.Upgrade("python3 notify.py " + url, 18765, ClaudeHook.Endpoint, "/new/local-auth.header"));
    }

    [Fact]
    public void AnOldCodexHookGetsTheKey()
    {
        var path = Path.Combine(_dir, "hooks.json");
        const string header = "/home/dev/.config/PhoneBox/local-auth.header";
        Assert.Null(CodexHook.Configure(true, 18765, 30, path));
        Assert.True(LocalAuthHooks.MigrateJson(path, 18765, header));
        Assert.Equal([ClaudeHook.HookCommand(18765, CodexHook.Endpoint, OperatingSystem.IsWindows(), header)], Commands(path));
        Assert.True(CodexHook.Installed(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOldCursorHookGetsTheKey(bool windows)
    {
        var path = Path.Combine(_dir, "hooks.json");
        var header = windows ? @"C:\Users\O'Neil\AppData\Roaming\PhoneBox\local-auth.header" : "/home/dev/.config/PhoneBox/local-auth.header";
        Assert.Null(CursorHook.Configure(true, 18765, 30, path, windows));
        Assert.True(LocalAuthHooks.MigrateJson(path, 18765, header));
        Assert.All(Commands(path), c => Assert.Equal(CursorHook.HookCommand(18765, windows, header), c));
        Assert.True(CursorHook.Installed(path));
        Assert.False(LocalAuthHooks.MigrateJson(path, 18765, header));
    }

    [Fact]
    public void AnOldPiExtensionIsWrittenAgainWithItsLabelAndSeconds()
    {
        var path = Path.Combine(_dir, "extensions", PiHook.FileName);
        const string header = "/home/dev/.config/PhoneBox/local-auth.header";
        Assert.Null(PiHook.Configure(true, 18765, 90, path, PiHook.GentleShellSource));
        Assert.True(LocalAuthHooks.MigratePi(path, 18765, header));
        Assert.Equal(PiHook.ExtensionText(18765, 90, PiHook.GentleShellSource, header), File.ReadAllText(path));
        Assert.False(LocalAuthHooks.MigratePi(path, 18765, header));
        // another port's extension belongs to another PhoneBox
        Assert.Null(PiHook.Configure(true, 19999, 90, path, PiHook.PiSource));
        Assert.False(LocalAuthHooks.MigratePi(path, 18765, header));
    }

    [Fact]
    public void MigrationLeavesAFileWithoutPhoneBoxAlone()
    {
        var path = Path.Combine(_dir, "settings.json");
        const string text = "{ // mine\n \"hooks\": { \"Stop\": [ { \"hooks\": [ { \"type\": \"command\", \"command\": \"say done\" } ] } ] } }";
        File.WriteAllText(path, text);
        Assert.False(LocalAuthHooks.MigrateJson(path, 18765, "/x/local-auth.header"));
        Assert.Equal(text, File.ReadAllText(path));
        Assert.False(LocalAuthHooks.MigrateJson(Path.Combine(_dir, "missing.json"), 18765, "/x/local-auth.header"));
    }
}
