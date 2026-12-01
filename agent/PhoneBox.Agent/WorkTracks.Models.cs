using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>One repository a Work tracks widget lists: "owner/name | main | Display name | project#".</summary>
public sealed record WorkTracksRepo(string Owner, string Name, string Main, string Label, int? Project)
{
    public string FullName => Owner + "/" + Name;
}

/// <summary>One line of a widget's repository list, parsed; Error says why a line could not be used (it is shown, not dropped).</summary>
public sealed record WorkTracksRepoLine(string Text, WorkTracksRepo? Repo, string? Error);

/// <summary>
/// One branch pushed recently. Ahead / Behind: against the repository's main branch, null when GitHub could not compare
/// them (unrelated histories). LastCommitAt: the tip commit's date (GitHub keeps no push time on a ref). Handoff: the first
/// lines of HANDOFF.md on that branch, null when the branch has none (or a widget turned the lines off).
/// </summary>
public sealed record WorkTrack(string Name, long LastCommitAt, int? Ahead, int? Behind, string Subject,
    IReadOnlyList<string> Tasks, IReadOnlyList<string>? Handoff, bool Stale);

/// <summary>More: the list was cut at the branch cap while it may still hold branches in the window.</summary>
public sealed record WorkTracksRepoState(string Repo, string Label, int? Project, string Main,
    IReadOnlyList<WorkTrack> Branches, bool More, string? Error);

public sealed record WorkTracksRate(int Limit, int Remaining, int Cost, long ResetAt);

/// <summary>
/// The last poll's result. ConfigErrors: the widget lines that could not be used. Notes: what the agent left out and why
/// (a GraphQL field GitHub did not know, the repository cap). Error: why the last poll failed (the lists are then the
/// previous poll's).
/// </summary>
public sealed record WorkTracksSnapshot(IReadOnlyList<WorkTracksRepoState> Repos, IReadOnlyList<string> ConfigErrors,
    IReadOnlyList<string> Notes, long? UpdatedAt, string? Error, WorkTracksRate? Rate);

/// <summary>The rules of the Work tracks widget that need no network: the repository lines, task ids, HANDOFF.md lines.</summary>
public static partial class WorkTracks
{
    public const string WidgetType = "worktracks";
    internal const int MaxRepos = 10;
    internal const int HandoffLines = 8;
    internal const int HandoffLineChars = 160;
    internal const int SubjectChars = 200;
    internal static readonly TimeSpan Window = TimeSpan.FromDays(7);
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    // GitHub's own rules: an owner is letters, digits and single hyphens (39 at most); a repository name letters, digits, ".", "_", "-"
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$")]
    private static partial Regex OwnerRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepoNameRegex();

    // RL-nn, DEP-nn, D-nn, X-nn: not inside a longer word ("XD-1", "MD-5") and not followed by more digits
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:RL|DEP|D|X)-[0-9]{1,4}(?![0-9])")]
    private static partial Regex TaskRegex();

    /// <summary>
    /// "owner/name | main | Display name | project#". Only owner/name is required: main defaults to "main", the display name
    /// to the repository's name. Null for an empty line or a "#" comment.
    /// </summary>
    public static WorkTracksRepoLine? ParseRepoLine(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0 || text.StartsWith('#')) return null;
        WorkTracksRepoLine Bad(string why) => new(text, null, why);
        var parts = text.Split('|').Select(p => p.Trim()).ToArray();
        if (parts.Length > 4) return Bad("too many '|' fields (owner/name | main | name | project#)");
        var slash = parts[0].Split('/');
        if (slash.Length != 2 || !OwnerRegex().IsMatch(slash[0]) || !RepoNameRegex().IsMatch(slash[1]) || slash[1] is "." or "..")
            return Bad("not an owner/name GitHub repository");
        var main = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : "main";
        if (!ValidBranch(main)) return Bad($"'{main}' is not a usable branch name");
        var label = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : slash[1];
        if (label.Length > 40) label = label[..40];
        int? project = null;
        if (parts.Length > 3 && parts[3].Length > 0)
        {
            if (!int.TryParse(parts[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n > 999)
                return Bad($"project '{parts[3]}' is not a number from 0 to 999");
            project = n;
        }
        return new(text, new(slash[0], slash[1], main, label, project), null);
    }

    /// <summary>
    /// A branch name git accepts that is also safe inside a GraphQL revision expression ("main:PLAN.md"): no ":", no
    /// spaces or control characters, no "..", not starting with "-" or "/".
    /// </summary>
    internal static bool ValidBranch(string b) =>
        b.Length is > 0 and <= 200 && !b.StartsWith('-') && !b.StartsWith('/') && !b.EndsWith('/') && !b.EndsWith(".lock", StringComparison.Ordinal)
        && !b.Contains("..", StringComparison.Ordinal) && !b.Contains("//", StringComparison.Ordinal) && !b.Contains("@{", StringComparison.Ordinal)
        && b.All(c => c > ' ' && c != 0x7f && c is not (':' or '~' or '^' or '?' or '*' or '[' or '\\'));

    /// <summary>The repository lines of the enabled Work tracks widgets (a "lines" option, or one text with a line per repository).</summary>
    internal static IEnumerable<string> RawLines(AgentConfig cfg) =>
        cfg.Widgets(enabledPagesOnly: true).Where(w => w.Type == WidgetType).SelectMany(w => w.Opt("repos") switch
        {
            { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? ""),
            { ValueKind: JsonValueKind.String } s => (s.GetString() ?? "").Split('\n'),
            _ => [],
        });

    /// <summary>
    /// The repositories to poll: every enabled widget's lines, the first mention of a repository winning, at most
    /// <see cref="MaxRepos"/>. Errors: the lines that could not be used, and the repositories over the cap.
    /// </summary>
    internal static (List<WorkTracksRepo> Repos, List<string> Errors) Repos(AgentConfig cfg)
    {
        var repos = new List<WorkTracksRepo>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in RawLines(cfg).Select(ParseRepoLine).OfType<WorkTracksRepoLine>())
        {
            if (line.Repo is not { } r) { errors.Add($"{line.Text}: {line.Error}"); continue; }
            if (!seen.Add(r.FullName)) continue;
            if (repos.Count == MaxRepos) { errors.Add($"{r.FullName}: not polled, only the first {MaxRepos} repositories are"); continue; }
            repos.Add(r);
        }
        return (repos, errors);
    }

    internal static bool WidgetWanted(AgentConfig cfg) => cfg.Widgets(enabledPagesOnly: true).Any(w => w.Type == WidgetType);

    /// <summary>An enabled Work tracks widget shows the HANDOFF.md lines (on by default).</summary>
    internal static bool HandoffWanted(AgentConfig cfg) =>
        cfg.Widgets(enabledPagesOnly: true).Any(w => w.Type == WidgetType && w.Bool("handoff") != false);

    /// <summary>The task ids in a text, in order of appearance, each once.</summary>
    public static IEnumerable<string> TaskIds(string? text) =>
        string.IsNullOrEmpty(text) ? [] : TaskRegex().Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal);

    /// <summary>The first <see cref="HandoffLines"/> non-empty lines, each cut at <see cref="HandoffLineChars"/> characters.</summary>
    public static IReadOnlyList<string>? HandoffHead(string? text) => text is null ? null
        : text.Split('\n').Select(l => l.TrimEnd('\r', ' ', '\t')).Where(l => l.Trim().Length > 0).Take(HandoffLines)
            .Select(l => Cut(l, HandoffLineChars)).ToList();

    internal static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
