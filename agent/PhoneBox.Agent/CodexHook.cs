using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Codex PermissionRequest hook: Codex posts an approval request to the local agent and waits for the phone's
/// Allow / Deny decision. An empty response leaves the normal Codex approval prompt in place.
/// </summary>
public static class CodexHook
{
    public const string Endpoint = "/api/hooks/codex/permission";
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    // Codex keeps its hooks in CODEX_HOME when that is set (as the agent sees it), otherwise in ~/.codex
    public static readonly string HooksPath = Path.Combine(
        Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } codexHome ? codexHome : Path.Combine(Home, ".codex"),
        "hooks.json");

    public static Task<object?> HandleAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor sessions, CancellationToken aborted) =>
        // SessionMonitor names Codex sessions by rollout file name rather than thread id, so the project comes from cwd.
        ClaudeHook.HandlePermissionAsync(input, cfg, approvals, sessions, aborted, "Codex", sessionPrefix: null, allowQuestions: false);

    public static bool Installed() => ClaudeHook.Installed(HooksPath, Endpoint);

    /// <summary>
    /// Codex runs a new or changed hook only once the user trusts it again (/hooks, or Settings › Hooks). When PhoneBox
    /// itself changed the hook (it added the local key at start, see <see cref="LocalAuthHooks"/>), this file says so
    /// until the hook is installed or removed again, or the user dismisses the note on the settings page.
    /// </summary>
    internal static readonly string RetrustPath = Path.Combine(AppPaths.ConfigDir, "codex-hook-retrust");

    public static bool RetrustNeeded() => File.Exists(RetrustPath);

    internal static void SetRetrust(bool needed, string? path = null)
    {
        path ??= RetrustPath;
        try
        {
            if (needed) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, ""); }
            else File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string? Configure(bool install, int port, int timeoutSec)
    {
        // a hook (re)installed or removed by the user: the note about PhoneBox's own change is answered
        SetRetrust(false);
        return ClaudeHook.Configure(install, port, timeoutSec, HooksPath, Endpoint, headerFile: LocalAuth.HookHeaderFile, transport: HookTransport.Current);
    }

    internal static bool Installed(string path) => ClaudeHook.Installed(path, Endpoint);

    internal static string? Configure(bool install, int port, int timeoutSec, string path, string? headerFile = null, HookTransport? transport = null) =>
        ClaudeHook.Configure(install, port, timeoutSec, path, Endpoint, headerFile: headerFile, transport: transport);
}
