using System.Runtime.InteropServices;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

[CollectionDefinition("Process umask and hook status", DisableParallelization = true)]
public sealed class ProcessUmaskCollection;

/// <summary>
/// The hooks' socket under umask 002, the default for a user on Ubuntu, Debian and Fedora (a group of their own), and the
/// hook status Settings shows when the hooks cannot be served. Both change state the whole test process shares (the
/// umask, <see cref="HookTransport.Problem"/>), so these run alone.
/// </summary>
[Collection("Process umask and hook status")]
public sealed class HookTransportUmaskTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pbu-" + Guid.NewGuid().ToString("N")[..8]);

    public HookTransportUmaskTests()
    {
        Directory.CreateDirectory(_dir);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_dir, HookTransport.Private);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [DllImport("libc", EntryPoint = "umask")]
    private static extern uint SetUmask(uint mask);

    [Fact]
    public void UnderUmask002TheSocketIsStillUsed()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode othersWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        var before = SetUmask(0b000_000_010); // 002
        try
        {
            // as AppPaths.EnsureConfig makes the config folder now: owner-only whatever the umask
            var made = Path.Combine(_dir, "made");
            Directory.CreateDirectory(made, HookTransport.Private);
            Assert.Equal(HookTransport.Private, File.GetUnixFileMode(made));
            Assert.NotNull(HookTransport.PrepareSocket(made, 18765, out var problem));
            Assert.Null(problem);

            // a folder made before (or by --config's owner) with the umask's 0775: closed, then used
            var old = Path.Combine(_dir, "old");
            Directory.CreateDirectory(old);
            Assert.NotEqual(UnixFileMode.None, File.GetUnixFileMode(old) & UnixFileMode.GroupWrite);
            Assert.NotNull(HookTransport.PrepareSocket(old, 18765, out problem));
            Assert.Null(problem);
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(old) & othersWrite);
            Assert.Equal(HookTransport.Private, File.GetUnixFileMode(Path.Combine(old, "run")));
        }
        finally { SetUmask(before); }
    }

    [Fact]
    public void SettingsSaysWhenAnInstalledHookGetsNoAnswer()
    {
        var path = Path.Combine(_dir, "hooks.json");
        Assert.Null(CursorHook.Configure(true, 18765, 30, path, windows: false));
        var before = HookTransport.Problem;
        try
        {
            HookTransport.Problem = "port 8767 for the coding-agent hooks could not be opened (in-use); restart PhoneBox";
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(CursorHook.Status(false, path, () => [], Path.Combine(_dir, "none.json"))));
            Assert.True(doc.RootElement.GetProperty("installed").GetBoolean());
            Assert.Contains("8767", doc.RootElement.GetProperty("transportProblem").GetString());
            HookTransport.Problem = null;
            using var fine = JsonDocument.Parse(JsonSerializer.Serialize(CursorHook.Status(false, path, () => [], Path.Combine(_dir, "none.json"))));
            Assert.Equal(JsonValueKind.Null, fine.RootElement.GetProperty("transportProblem").ValueKind);
        }
        finally { HookTransport.Problem = before; }
    }
}
