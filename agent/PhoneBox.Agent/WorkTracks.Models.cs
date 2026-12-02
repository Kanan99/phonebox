using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>A named group of repositories a Work tracks widget shows together ("DFC: owner/a, owner/b").</summary>
public sealed record WorkTracksSection(string Name, IReadOnlyList<string> Repos);

/// <summary>
/// One branch with commits in the window. Ahead / Behind: against the repository's default branch, null when GitHub could
/// not compare them (unrelated histories, or Ref.compare is off). LastCommitAt: the tip commit's date (GitHub keeps no
/// push time on a branch). Handoff: the first lines of HANDOFF.md on that branch, null when it has none (or no widget
/// shows them).
/// </summary>
public sealed record WorkTrack(string Name, long LastCommitAt, int? Ahead, int? Behind, string Subject,
    IReadOnlyList<string> Tasks, IReadOnlyList<string>? Handoff);

/// <summary>
/// One repository: its default branch, last push, and its branches in the window (newest first). Hidden: branches in the
/// window left out by the per-repository cap. More: GitHub listed only the first 100 branches, so a recent one may be
/// missing. Error: why GitHub could not return it (renamed, no access).
/// </summary>
public sealed record WorkTracksRepoState(string Repo, string? Main, long? PushedAt, IReadOnlyList<WorkTrack> Branches,
    int Hidden, bool More, string? Error);

public sealed record WorkTracksRate(int Limit, int Remaining, int Cost, long ResetAt);

/// <summary>
/// The last poll's result. Viewer: the GitHub account gh is signed in as. Days: the window polled (the largest any widget
/// asks for; each widget cuts to its own). ConfigErrors: section lines that could not be used. Notes: what the agent left
/// out and why. Error: why the last poll failed (the lists are then the previous poll's).
/// </summary>
public sealed record WorkTracksSnapshot(IReadOnlyList<WorkTracksRepoState> Repos, IReadOnlyList<string> ConfigErrors,
    IReadOnlyList<string> Notes, long? UpdatedAt, string? Error, WorkTracksRate? Rate, string? Viewer, int Days);

/// <summary>The rules of the Work tracks widget that need no network: section lines, the window, task ids, HANDOFF.md lines.</summary>
public static partial class WorkTracks
{
    public const string WidgetType = "worktracks";
    internal const int MaxListed = 30;
    internal const int DefaultDays = 30;
    internal const int MaxDays = 90;
    internal const int HandoffLines = 8;
    internal const int HandoffLineChars = 160;
    internal const int SubjectChars = 200;
    internal const int SectionNameChars = 24;

    // GitHub's own rules: an owner is letters, digits and single hyphens (39 at most); a repository name letters, digits, ".", "_", "-"
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$")]
    private static partial Regex OwnerRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepoNameRegex();

    // RL-nn, DEP-nn, D-nn, X-nn: not inside a longer word ("XD-1", "MD-5") and not followed by more digits
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:RL|DEP|D|X)-[0-9]{1,4}(?![0-9])")]
    private static partial Regex TaskRegex();

    /// <summary>"owner/name" as GitHub allows it.</summary>
    public static bool ValidRepo(string? text)
    {
        var parts = (text ?? "").Split('/');
        return parts.Length == 2 && OwnerRegex().IsMatch(parts[0]) && RepoNameRegex().IsMatch(parts[1]) && parts[1] is not ("." or "..");
    }

    /// <summary>
    /// "Name: owner/a, owner/b" (commas or spaces between repositories). Null for an empty line or a "#" comment. Error
    /// names the part that could not be used; the usable repositories of the line are kept.
    /// </summary>
    public static (WorkTracksSection? Section, string? Error)? ParseSectionLine(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0 || text.StartsWith('#')) return null;
        var colon = text.IndexOf(':');
        if (colon <= 0) return (null, $"{Cut(text, 60)}: write it as 'Section name: owner/repo, owner/repo'");
        var name = Cut(text[..colon].Trim(), SectionNameChars);
        if (name.Length == 0) return (null, $"{Cut(text, 60)}: the section has no name");
        var tokens = text[(colon + 1)..].Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var bad = tokens.Where(t => !ValidRepo(t)).ToList();
        var repos = tokens.Where(ValidRepo).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (new(name, repos), bad.Count == 0 ? null : $"{name}: not an owner/repo: {string.Join(", ", bad.Select(b => Cut(b, 40)))}");
    }

    /// <summary>The section lines of the enabled Work tracks widgets (a "lines" option, or one text with a line per section).</summary>
    internal static IEnumerable<string> RawLines(AgentConfig cfg) =>
        Widgets(cfg).SelectMany(w => w.Opt("sections") switch
        {
            { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? ""),
            { ValueKind: JsonValueKind.String } s => (s.GetString() ?? "").Split('\n'),
            _ => [],
        });

    private static IEnumerable<WidgetConfig> Widgets(AgentConfig cfg) => cfg.Widgets(enabledPagesOnly: true).Where(w => w.Type == WidgetType);

    /// <summary>
    /// The sections of every enabled widget, and the repositories they list (each once, at most <see cref="MaxListed"/>).
    /// A repository in two sections stays in the first and is reported. Errors are shown on the widget, never dropped.
    /// </summary>
    internal static (List<WorkTracksSection> Sections, List<string> Listed, List<string> Errors) Sections(AgentConfig cfg)
    {
        var sections = new List<WorkTracksSection>();
        var errors = new List<string>();
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var listed = new List<string>();
        foreach (var parsed in RawLines(cfg).Select(ParseSectionLine).OfType<(WorkTracksSection? Section, string? Error)>())
        {
            if (parsed.Error is { } e) errors.Add(e);
            if (parsed.Section is not { } s) continue;
            var kept = new List<string>();
            foreach (var r in s.Repos)
            {
                if (owner.TryGetValue(r, out var first))
                {
                    if (!string.Equals(first, s.Name, StringComparison.OrdinalIgnoreCase)) errors.Add($"{r} is in {first} and {s.Name}: shown in {first}");
                    continue;
                }
                if (listed.Count == MaxListed) { errors.Add($"{r}: not polled, only {MaxListed} listed repositories are"); continue; }
                owner[r] = s.Name;
                listed.Add(r);
                kept.Add(r);
            }
            sections.Add(s with { Repos = kept });
        }
        return (sections, listed, errors);
    }

    internal static bool WidgetWanted(AgentConfig cfg) => Widgets(cfg).Any();

    /// <summary>The window to poll: the longest any enabled widget asks for (1 to 90 days, 30 by default).</summary>
    internal static int Days(AgentConfig cfg) =>
        Widgets(cfg).Select(w => Math.Clamp(w.Int("days") ?? DefaultDays, 1, MaxDays)).DefaultIfEmpty(DefaultDays).Max();

    /// <summary>An enabled widget shows the HANDOFF.md lines (on by default).</summary>
    internal static bool HandoffWanted(AgentConfig cfg) => Widgets(cfg).Any(w => w.Bool("handoff") != false);

    /// <summary>An enabled widget shows the active repositories that are in none of its sections (on by default).</summary>
    internal static bool OtherWanted(AgentConfig cfg) => Widgets(cfg).Any(w => w.Bool("other") != false);

    /// <summary>The task ids in a text, in order of appearance, each once.</summary>
    public static IEnumerable<string> TaskIds(string? text) =>
        string.IsNullOrEmpty(text) ? [] : TaskRegex().Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal);

    /// <summary>The first <see cref="HandoffLines"/> non-empty lines, each cut at <see cref="HandoffLineChars"/> characters.</summary>
    public static IReadOnlyList<string>? HandoffHead(string? text) => text is null ? null
        : text.Split('\n').Select(l => l.TrimEnd('\r', ' ', '\t')).Where(l => l.Trim().Length > 0).Take(HandoffLines)
            .Select(l => Cut(l, HandoffLineChars)).ToList();

    internal static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
