using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>A named group of repositories a Work tracks widget shows together ("DFC: owner/a, owner/b").</summary>
public sealed record WorkTracksSection(string Name, IReadOnlyList<string> Repos);

/// <summary>
/// The status a work-track session writes on line 1 of HANDOFF.md:
/// <c>&lt;!-- track: state=blocked; waiting=Proceed on step 3; decisions=2; at=2026-12-02T13:40Z --&gt;</c>.
/// State: working, blocked, review or done (lower case), or any other value as written (cut). At: unix ms, null without
/// a readable time.
/// </summary>
public sealed record TrackStatus(string State, string? Waiting, int? Decisions, long? At);

/// <summary>
/// One branch with commits in the window. Ahead / Behind: against the repository's default branch, null when GitHub could
/// not compare them (unrelated histories, or Ref.compare is off). LastCommitAt: the tip commit's date (GitHub keeps no
/// push time on a branch). Subject / WorkAt: the newest commit that is not a status-only commit (subject starting with
/// "handoff:"), so a status update does not make the branch look freshly worked on; WorkAt is null when the last commits
/// are all status commits. Handoff: the first lines of HANDOFF.md without its status line, null when the branch has none
/// (or no widget shows them). Status: that status line, sent whatever the HANDOFF option says. SessionUrl: the cloud
/// session that made the tip commit, from its last "Claude-Session:" trailer (only a strictly matching
/// https://claude.ai/code/session_… address; the message itself never leaves the agent). Pr: the branch's most recently
/// updated pull request, null without one (or when GitHub's API lacks the fields).
/// </summary>
public sealed record WorkTrack(string Name, long LastCommitAt, int? Ahead, int? Behind, string Subject,
    IReadOnlyList<string> Tasks, IReadOnlyList<string>? Handoff, TrackStatus? Status = null, long? WorkAt = null,
    string? SessionUrl = null, TrackPr? Pr = null);

/// <summary>
/// The pull request whose head is a track's branch. Repo: the repository it is in (another one for a pull request from a
/// fork). State: OPEN, MERGED or CLOSED. Review: APPROVED, CHANGES_REQUESTED or REVIEW_REQUIRED, null when GitHub gives
/// none. Ci: the overall check state of the branch's tip commit (SUCCESS, FAILURE, ERROR, PENDING or EXPECTED), null
/// without checks. Only these values are kept; anything else is dropped, never passed on.
/// </summary>
public sealed record TrackPr(string Repo, int Number, string State, bool Draft, string? Review, string? Ci);

/// <summary>
/// One repository: its default branch, last push, and its branches in the window (newest first). Hidden: branches in the
/// window left out by the per-repository cap. More: GitHub has more branches than were read (Checked: how many were, up
/// to 300), so a recent one may be missing. Error: why GitHub could not return it (renamed, no access).
/// </summary>
public sealed record WorkTracksRepoState(string Repo, string? Main, long? PushedAt, IReadOnlyList<WorkTrack> Branches,
    int Hidden, bool More, string? Error, int Checked = 0);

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
    internal const int WaitingChars = 120;
    internal const int StateChars = 24;

    // GitHub's own rules: an owner is letters, digits and single hyphens (39 at most); a repository name letters, digits, ".", "_", "-"
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$")]
    private static partial Regex OwnerRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepoNameRegex();

    // line 1 of HANDOFF.md: "<!-- track: key=value; key=value -->", the comment alone on the line (the body stops at the first "-->")
    [GeneratedRegex(@"^\s*<!--\s*track:(?<body>(?:(?!-->).)*)-->\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrackLineRegex();

    // a whole line "Claude-Session: https://claude.ai/code/session_<letters and digits>", nothing before or after the address
    [GeneratedRegex(@"^[ \t]*Claude-Session:[ \t]*(?<url>https://claude\.ai/code/session_[A-Za-z0-9]{1,64})[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SessionTrailerRegex();

    /// <summary>The task id prefixes of a widget without the option (RL-nn, DEP-nn, D-nn, X-nn).</summary>
    internal static readonly string[] DefaultTaskPrefixes = ["RL", "DEP", "D", "X"];
    internal const int MaxTaskPrefixes = 20;

    [GeneratedRegex(@"^[A-Z]{1,6}$")]
    private static partial Regex TaskPrefixRegex();

    // one regex per set of prefixes (the widgets' together, so a handful at most)
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> TaskRegexes = new(StringComparer.Ordinal);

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
    internal static IEnumerable<string> RawLines(AgentConfig cfg) => Widgets(cfg).SelectMany(RawLines);

    /// <summary>One widget's section lines.</summary>
    internal static IEnumerable<string> RawLines(WidgetConfig w) => w.Opt("sections") switch
    {
        { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? ""),
        { ValueKind: JsonValueKind.String } s => (s.GetString() ?? "").Split('\n'),
        _ => [],
    };

    private static IEnumerable<WidgetConfig> Widgets(AgentConfig cfg) => cfg.Widgets(enabledPagesOnly: true).Where(w => w.Type == WidgetType);

    /// <summary>
    /// The sections of every enabled widget, and the repositories they list (each once, at most <see cref="MaxListed"/>).
    /// A repository in two sections stays in the first and is reported. Errors are shown on the widget, never dropped.
    /// </summary>
    internal static (List<WorkTracksSection> Sections, List<string> Listed, List<string> Errors) Sections(AgentConfig cfg)
    {
        var all = Sections(RawLines(cfg));
        // the task prefix errors of every widget, each once (two widgets with the same typo say it once)
        foreach (var e in Widgets(cfg).SelectMany(w => ParseTaskPrefixes(w.Opt("taskPrefixes")).Errors).Distinct(StringComparer.Ordinal))
            all.Errors.Add(e);
        return all;
    }

    /// <summary>
    /// One widget's own sections, read by the same rules as all of them together, and its own errors: also a repository it
    /// lists that is not polled because the widgets together list more than <see cref="MaxListed"/>.
    /// </summary>
    internal static (List<WorkTracksSection> Sections, List<string> Errors) WidgetSections(AgentConfig cfg, WidgetConfig w)
    {
        var (sections, _, errors) = Sections(RawLines(w));
        errors.AddRange(ParseTaskPrefixes(w.Opt("taskPrefixes")).Errors);
        var polled = new HashSet<string>(Sections(cfg).Listed, StringComparer.OrdinalIgnoreCase);
        foreach (var r in sections.SelectMany(s => s.Repos).Where(r => !polled.Contains(r)))
            errors.Add($"{r}: not polled, only {MaxListed} listed repositories are");
        return (sections, errors);
    }

    private static (List<WorkTracksSection> Sections, List<string> Listed, List<string> Errors) Sections(IEnumerable<string> lines)
    {
        var sections = new List<WorkTracksSection>();
        var errors = new List<string>();
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var listed = new List<string>();
        foreach (var parsed in lines.Select(ParseSectionLine).OfType<(WorkTracksSection? Section, string? Error)>())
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

    /// <summary>An enabled widget alerts the phone when a track becomes blocked (on by default).</summary>
    internal static bool AlertsWanted(AgentConfig cfg) => Widgets(cfg).Any(w => w.Bool("alerts") != false);

    /// <summary>An enabled widget with alerts on also wakes the screen for them at night, 23:00 to 07:00 (off by default).</summary>
    internal static bool AlertNightWanted(AgentConfig cfg) => Widgets(cfg).Any(w => w.Bool("alerts") != false && w.Bool("alertNight") == true);

    /// <summary>The section a repository is listed in (the first one), for alert texts; null when it is in none.</summary>
    internal static Dictionary<string, string> SectionOf(AgentConfig cfg)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Sections(cfg).Sections)
            foreach (var r in s.Repos) map.TryAdd(r, s.Name);
        return map;
    }

    /// <summary>
    /// An enabled widget asks for the repositories the account collaborates on too (off by default). Discovery is one
    /// request for all widgets, so one widget asking is enough.
    /// </summary>
    internal static bool CollaboratorsWanted(AgentConfig cfg) => Widgets(cfg).Any(w => w.Bool("collaborators") == true);

    /// <summary>An enabled widget shows the active repositories that are in none of its sections (on by default).</summary>
    internal static bool OtherWanted(AgentConfig cfg) => Widgets(cfg).Any(OtherFor);

    /// <summary>
    /// A widget shows Other (option otherRepos): "on" always, "off" never, "auto" (the default) only while the widget lists
    /// no repository or its "only" names Other, so a new widget shows everything and one with sections only its own.
    /// Without otherRepos (saved before it existed), the old boolean "other": false still means never; true was only the
    /// default the settings page wrote into every widget, so it means auto.
    /// </summary>
    internal static bool OtherFor(WidgetConfig w)
    {
        var mode = w.Str("otherRepos") ?? (w.Bool("other") == false ? "off" : "auto");
        return mode switch
        {
            "on" => true,
            "off" => false,
            _ => !Sections(RawLines(w)).Listed.Any()
                || (w.Str("only") ?? "").Split(',').Any(x => x.Trim().Equals("other", StringComparison.OrdinalIgnoreCase)),
        };
    }

    /// <summary>
    /// A widget's task id prefixes: the option as a text ("RL, DEP D": commas or spaces) or a list; without the option the
    /// defaults, an empty text none. Each is 1 to 6 capital letters; anything else is reported and left out. At most
    /// <see cref="MaxTaskPrefixes"/>.
    /// </summary>
    public static (List<string> Prefixes, List<string> Errors) ParseTaskPrefixes(JsonElement? option)
    {
        IEnumerable<string> raw = option switch
        {
            null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => DefaultTaskPrefixes,
            // commas or any white space (the phone's /[\s,]+/: no-break spaces and a BOM too)
            { ValueKind: JsonValueKind.String } s => SplitPrefixes(s.GetString() ?? ""),
            { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "").Trim() : "?"),
            _ => ["?"],
        };
        var prefixes = new List<string>();
        var bad = new List<string>();
        foreach (var p in raw.Where(p => p.Length > 0))
        {
            if (!TaskPrefixRegex().IsMatch(p)) { bad.Add(Cut(Printable(p), 12)); continue; }
            if (!prefixes.Contains(p, StringComparer.Ordinal)) prefixes.Add(p);
        }
        var errors = new List<string>();
        if (bad.Count > 0) errors.Add($"Task prefixes: not 1 to 6 capital letters: {string.Join(", ", bad.Take(5))}");
        if (prefixes.Count > MaxTaskPrefixes)
        {
            errors.Add($"Task prefixes: only the first {MaxTaskPrefixes} are used");
            prefixes = prefixes.Take(MaxTaskPrefixes).ToList();
        }
        return (prefixes, errors);
    }

    private static IEnumerable<string> SplitPrefixes(string text)
    {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var c in text)
        {
            if (c == ',' || char.IsWhiteSpace(c) || c == '\uFEFF') { if (current.Length > 0) parts.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        if (current.Length > 0) parts.Add(current.ToString());
        return parts;
    }

    /// <summary>The prefixes of every enabled widget together (each widget then shows only its own), sorted.</summary>
    internal static List<string> TaskPrefixes(AgentConfig cfg) =>
        Widgets(cfg).SelectMany(w => ParseTaskPrefixes(w.Opt("taskPrefixes")).Prefixes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The task ids in a text, in order of appearance, each once: PREFIX-nnnn (1 to 4 digits) for one of
    /// <paramref name="prefixes"/> (the defaults when null; none when empty), not inside a longer word ("XD-1" is no D-1)
    /// and not followed by more digits.
    /// </summary>
    public static IEnumerable<string> TaskIds(string? text, IReadOnlyCollection<string>? prefixes = null)
    {
        prefixes ??= DefaultTaskPrefixes;
        if (string.IsNullOrEmpty(text) || prefixes.Count == 0) return [];
        // only validated prefixes ([A-Z]{1,6}) get here, so they need no escaping
        var key = string.Join("|", prefixes.Where(p => TaskPrefixRegex().IsMatch(p)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        if (key.Length == 0) return [];
        var regex = TaskRegexes.GetOrAdd(key, k => new Regex($"(?<![A-Za-z0-9])(?:{k})-[0-9]{{1,4}}(?![0-9])", RegexOptions.CultureInvariant));
        return regex.Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal);
    }

    /// <summary>
    /// A track status line, or null when the line is not one or has no state (a malformed line is ignored, never an
    /// error). Keys are separated by ";" in any order; unknown keys are skipped; a value cannot hold ";".
    /// </summary>
    public static TrackStatus? ParseTrackLine(string? line)
    {
        if (line is null) return null;
        var m = TrackLineRegex().Match(line.TrimStart('\uFEFF').TrimEnd('\r'));
        if (!m.Success) return null;
        string? state = null, waiting = null;
        int? decisions = null;
        long? at = null;
        foreach (var part in m.Groups["body"].Value.Split(';'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var value = Printable(part[(eq + 1)..]).Trim();
            switch (part[..eq].Trim().ToLowerInvariant())
            {
                case "state": state = value; break;
                case "waiting": waiting = value.Length == 0 ? null : Cut(value, WaitingChars); break;
                case "decisions":
                    decisions = int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
                    break;
                case "at":
                    at = DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var t)
                        ? t.ToUnixTimeMilliseconds() : null;
                    break;
            }
        }
        if (string.IsNullOrEmpty(state)) return null;
        var lower = state.ToLowerInvariant();
        state = lower is "working" or "blocked" or "review" or "done" ? lower : Cut(state, StateChars);
        return new(state, waiting, decisions, at);
    }

    /// <summary>
    /// HANDOFF.md split into its status line (line 1 only; a "&lt;!-- track:" comment there is left out of the lines even
    /// when it cannot be read) and its first <see cref="HandoffLines"/> lines. Null text: no file.
    /// </summary>
    public static (TrackStatus? Status, IReadOnlyList<string>? Head) ReadHandoff(string? text)
    {
        if (text is null) return (null, null);
        var t = text.TrimStart('\uFEFF');
        var nl = t.IndexOf('\n');
        var first = (nl < 0 ? t : t[..nl]).TrimEnd('\r');
        if (!TrackLineRegex().IsMatch(first)) return (null, HandoffHead(t));
        return (ParseTrackLine(first), HandoffHead(nl < 0 ? "" : t[(nl + 1)..]));
    }

    /// <summary>
    /// The session address of a commit message's last "Claude-Session:" line, or null. Strict: https, the claude.ai host,
    /// the /code/session_ path and an id of letters and digits, alone on its line (a squash merge may carry it mid-body).
    /// </summary>
    public static string? SessionUrl(string? message) =>
        string.IsNullOrEmpty(message) ? null : SessionTrailerRegex().Matches(message).LastOrDefault()?.Groups["url"].Value;

    /// <summary>A status-only commit (the convention in docs/WORK_TRACKS.md): its subject starts with "handoff:".</summary>
    public static bool IsStatusCommit(string? subject) =>
        subject is not null && subject.TrimStart().StartsWith("handoff:", StringComparison.OrdinalIgnoreCase);

    // no control, format (bidi overrides, zero-width) or line/paragraph separator characters: the text is shown on the phone
    private static string Printable(string s) => new(s.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) is not
        (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)).ToArray());

    /// <summary>The first <see cref="HandoffLines"/> non-empty lines, each cut at <see cref="HandoffLineChars"/> characters.</summary>
    public static IReadOnlyList<string>? HandoffHead(string? text) => text is null ? null
        : text.Split('\n').Select(l => l.TrimEnd('\r', ' ', '\t')).Where(l => l.Trim().Length > 0).Take(HandoffLines)
            .Select(l => Cut(l, HandoffLineChars)).ToList();

    internal static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
