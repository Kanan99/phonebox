using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The two GraphQL requests of a Work tracks poll, and reading their answers.
/// <list type="number">
/// <item>Discovery: the signed-in account's repositories (its own and its organisations'), newest push first, plus every
/// repository a widget lists; for each, its default branch, last push, and the name and date of up to 100 branches. Cheap,
/// and it does not depend on GitHub's branch order (which ignores commit dates for branches).</item>
/// <item>Details, only for the branches with commits in the window: ahead / behind, recent commit subjects, HANDOFF.md.</item>
/// </list>
/// Owners, names and branches travel as GraphQL variables: the query text holds only aliases and variable names.
/// </summary>
public static class WorkTracksQuery
{
    internal const int DiscoverRepos = 30;
    internal const int BranchesListed = 100;
    internal const int MaxBranchesPerRepo = 50;
    internal const int MaxBranches = 150;
    internal const int HistoryDepth = 10;

    /// <summary>Compare: ahead / behind per branch (Ref.compare). Handoff: HANDOFF.md per branch (Commit.file).</summary>
    public sealed record Features(bool Compare = true, bool Handoff = true);

    /// <summary>A repository as discovery saw it; Branches: (name, tip commit date) of every listed branch.</summary>
    public sealed record RepoInfo(string Repo, string? Main, DateTimeOffset? PushedAt, bool Archived,
        IReadOnlyList<(string Name, DateTimeOffset At)> Branches, bool More, string? Error);

    public sealed record Discovery(string? Viewer, List<RepoInfo> Repos, WorkTracksRate? Rate);

    /// <summary>The branches whose details are asked for, per repository (newest first, after the caps).</summary>
    public sealed record Pick(RepoInfo Repo, IReadOnlyList<string> Branches, int Hidden);

    private const string RefsFields = """
        nameWithOwner pushedAt isArchived defaultBranchRef { name }
              refs(refPrefix:"refs/heads/", first:100) { totalCount nodes { name target { ... on Commit { committedDate } } } }
        """;

    // ---------------------------------------------------------------- 1. discovery

    public static (string Query, List<KeyValuePair<string, string>> Variables) BuildDiscovery(IReadOnlyList<string> listed)
    {
        var vars = new List<KeyValuePair<string, string>>();
        var decl = new List<string>();
        var body = new StringBuilder();
        body.Append($"  viewer {{ login\n    repositories(first:{DiscoverRepos}, ownerAffiliations:[OWNER, ORGANIZATION_MEMBER], orderBy:{{field:PUSHED_AT, direction:DESC}}) {{\n");
        body.Append($"      nodes {{ {RefsFields} }} }} }}\n");
        for (var i = 0; i < listed.Count; i++)
        {
            var (owner, name) = Split(listed[i]);
            vars.Add(new($"o{i}", owner));
            vars.Add(new($"n{i}", name));
            decl.Add($"$o{i}:String!");
            decl.Add($"$n{i}:String!");
            body.Append($"  l{i}: repository(owner:$o{i}, name:$n{i}) {{ {RefsFields} }}\n");
        }
        var head = decl.Count == 0 ? "query" : $"query({string.Join(", ", decl)})";
        return ($"{head} {{\n  rateLimit {{ limit cost remaining resetAt }}\n{body}}}", vars);
    }

    public static Discovery ParseDiscovery(string json, IReadOnlyList<string> listed)
    {
        using var doc = JsonDocument.Parse(json);
        var (data, errorsByAlias) = Read(doc.RootElement);
        var repos = new Dictionary<string, RepoInfo>(StringComparer.OrdinalIgnoreCase);
        string? viewer = null;
        if (data.TryGetProperty("viewer", out var v) && v.ValueKind == JsonValueKind.Object)
        {
            viewer = Str(v, "login");
            if (v.TryGetProperty("repositories", out var rs) && rs.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
                foreach (var n in nodes.EnumerateArray())
                    if (RepoOf(n) is { } r) repos.TryAdd(r.Repo, r);
        }
        for (var i = 0; i < listed.Count; i++)
        {
            if (data.TryGetProperty("l" + i, out var n) && RepoOf(n) is { } r) { repos[r.Repo] = r; continue; }
            if (!repos.ContainsKey(listed[i]))
                repos[listed[i]] = new(listed[i], null, null, false, [], false,
                    errorsByAlias.GetValueOrDefault("l" + i) ?? "GitHub did not return this repository");
        }
        return new(viewer, [.. repos.Values], Rate(data));
    }

    private static RepoInfo? RepoOf(JsonElement n)
    {
        if (n.ValueKind != JsonValueKind.Object || Str(n, "nameWithOwner") is not { } name) return null;
        var main = n.TryGetProperty("defaultBranchRef", out var d) && d.ValueKind == JsonValueKind.Object ? Str(d, "name") : null;
        DateTimeOffset? pushed = DateTimeOffset.TryParse(Str(n, "pushedAt"), out var p) ? p : null;
        var branches = new List<(string, DateTimeOffset)>();
        var more = false;
        if (n.TryGetProperty("refs", out var refs) && refs.ValueKind == JsonValueKind.Object
            && refs.TryGetProperty("nodes", out var rn) && rn.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in rn.EnumerateArray())
                if (Str(b, "name") is { } bn && b.TryGetProperty("target", out var t) && DateTimeOffset.TryParse(Str(t, "committedDate"), out var at))
                    branches.Add((bn, at));
            more = Int(refs, "totalCount") is { } total && total > rn.GetArrayLength();
        }
        return new(name, main, pushed, n.TryGetProperty("isArchived", out var a) && a.ValueKind == JsonValueKind.True, branches, more, null);
    }

    /// <summary>
    /// What to show: listed repositories always; others (only while <paramref name="others"/>, i.e. a widget shows Other)
    /// when pushed (or with a branch commit) in the window and not archived. Branches: those with commits in the window
    /// other than the default one, newest first, at most <see cref="MaxBranchesPerRepo"/> per repository and
    /// <see cref="MaxBranches"/> in all. Listed repositories take the budget first, so busy unlisted ones cannot crowd
    /// a section's branches out.
    /// </summary>
    public static List<Pick> Choose(IEnumerable<RepoInfo> repos, IReadOnlyCollection<string> listed, DateTimeOffset now, int days, bool others = true)
    {
        var since = now - TimeSpan.FromDays(days);
        var isListed = new HashSet<string>(listed, StringComparer.OrdinalIgnoreCase);
        var picks = new List<Pick>();
        var budget = MaxBranches;
        foreach (var r in repos.OrderByDescending(r => isListed.Contains(r.Repo)).ThenByDescending(r => r.PushedAt ?? DateTimeOffset.MinValue))
        {
            var recent = r.Branches.Where(b => b.At >= since && b.Name != r.Main).OrderByDescending(b => b.At).Select(b => b.Name).ToList();
            var active = (r.PushedAt is { } p && p >= since) || recent.Count > 0;
            if (!isListed.Contains(r.Repo) && (!others || r.Archived || !active || r.Error is not null)) continue;
            var take = Math.Min(Math.Min(recent.Count, MaxBranchesPerRepo), budget);
            budget -= take;
            picks.Add(new(r, recent.Take(take).ToList(), recent.Count - take));
        }
        return picks;
    }

    // ---------------------------------------------------------------- 2. details

    public static (string Query, List<KeyValuePair<string, string>> Variables) BuildDetails(IReadOnlyList<Pick> picks, Features f)
    {
        var vars = new List<KeyValuePair<string, string>>();
        var decl = new List<string>();
        var body = new StringBuilder();
        for (var i = 0; i < picks.Count; i++)
        {
            var p = picks[i];
            if (p.Branches.Count == 0) continue;
            var (owner, name) = Split(p.Repo.Repo);
            vars.Add(new($"o{i}", owner));
            vars.Add(new($"n{i}", name));
            decl.Add($"$o{i}:String!");
            decl.Add($"$n{i}:String!");
            var compare = f.Compare && p.Repo.Main is not null;
            if (compare) { vars.Add(new($"m{i}", p.Repo.Main!)); decl.Add($"$m{i}:String!"); }
            body.Append($"  d{i}: repository(owner:$o{i}, name:$n{i}) {{\n");
            for (var k = 0; k < p.Branches.Count; k++)
            {
                vars.Add(new($"r{i}_{k}", "refs/heads/" + p.Branches[k]));
                decl.Add($"$r{i}_{k}:String!");
                body.Append($"    b{k}: ref(qualifiedName:$r{i}_{k}) {{ name\n");
                if (compare) body.Append($"      compare(headRef:$m{i}) {{ aheadBy behindBy }}\n");
                body.Append("      target { ... on Commit { committedDate messageHeadline message\n");
                body.Append($"        history(first:{HistoryDepth}) {{ nodes {{ messageHeadline committedDate }} }}\n");
                if (f.Handoff) body.Append("        handoff: file(path:\"HANDOFF.md\") { object { ... on Blob { text isBinary } } }\n");
                body.Append("      } } }\n");
            }
            body.Append("  }\n");
        }
        return ($"query({string.Join(", ", decl)}) {{\n  rateLimit {{ limit cost remaining resetAt }}\n{body}}}", vars);
    }

    /// <summary>Reads the details answer into one state per picked repository (a branch deleted since discovery is left out).</summary>
    public static (List<WorkTracksRepoState> Repos, WorkTracksRate? Rate) ParseDetails(string? json, IReadOnlyList<Pick> picks)
    {
        JsonDocument? doc = json is null ? null : JsonDocument.Parse(json);
        try
        {
            JsonElement data = default;
            var errorsByAlias = new Dictionary<string, string>();
            if (doc is not null) (data, errorsByAlias) = Read(doc.RootElement);
            var states = new List<WorkTracksRepoState>();
            for (var i = 0; i < picks.Count; i++)
            {
                var p = picks[i];
                var branches = new List<WorkTrack>();
                string? error = p.Repo.Error;
                if (p.Branches.Count > 0 && doc is not null)
                {
                    if (data.TryGetProperty("d" + i, out var repo) && repo.ValueKind == JsonValueKind.Object)
                    {
                        for (var k = 0; k < p.Branches.Count; k++)
                            if (repo.TryGetProperty("b" + k, out var b) && b.ValueKind == JsonValueKind.Object
                                && b.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.Object
                                && DateTimeOffset.TryParse(Str(t, "committedDate"), out var at))
                                branches.Add(Branch(p.Branches[k], at, b, t));
                    }
                    else error ??= errorsByAlias.GetValueOrDefault("d" + i) ?? "GitHub did not return this repository's branches";
                }
                branches.Sort((a, b) => b.LastCommitAt.CompareTo(a.LastCommitAt));
                states.Add(new(p.Repo.Repo, p.Repo.Main, p.Repo.PushedAt?.ToUnixTimeMilliseconds(), branches, p.Hidden, p.Repo.More, error));
            }
            return (states, doc is null ? null : Rate(data));
        }
        finally { doc?.Dispose(); }
    }

    private static WorkTrack Branch(string name, DateTimeOffset at, JsonElement node, JsonElement commit)
    {
        int? ahead = null, behind = null;
        if (node.TryGetProperty("compare", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            // compare() takes this branch as the base and the default branch as the head: its "ahead" is this branch's "behind"
            behind = Int(c, "aheadBy");
            ahead = Int(c, "behindBy");
        }
        var history = new List<(string Subject, DateTimeOffset? At)>();
        if (commit.TryGetProperty("history", out var h) && h.ValueKind == JsonValueKind.Object
            && h.TryGetProperty("nodes", out var hn) && hn.ValueKind == JsonValueKind.Array)
            foreach (var x in hn.EnumerateArray())
                if (Str(x, "messageHeadline") is { } line)
                    history.Add((line, DateTimeOffset.TryParse(Str(x, "committedDate"), out var c2) ? c2 : null));
        var subjects = history.Select(x => x.Subject).ToList();
        // the newest commit that is real work, not a status update ("handoff: ..."): its subject and time describe the row
        var work = history.FirstOrDefault(x => !WorkTracks.IsStatusCommit(x.Subject));
        var subject = work.Subject ?? Str(commit, "messageHeadline") ?? subjects.FirstOrDefault() ?? "";
        // all fetched commits are status commits: the real work is older than the oldest of them, so that is the time shown
        long? workAt = work.Subject is not null ? (work.At ?? at).ToUnixTimeMilliseconds()
            : history.Count > 0 && history[^1].At is { } oldest ? oldest.ToUnixTimeMilliseconds() : null;
        // the branch's own commits only: the newest "ahead" ones (just the tip when the comparison is unknown)
        var own = subjects.Take(Math.Clamp(ahead ?? 1, 0, HistoryDepth));
        var tasks = WorkTracks.TaskIds(name).Concat(own.SelectMany(WorkTracks.TaskIds)).Distinct(StringComparer.Ordinal).ToList();
        string? handoff = null;
        if (commit.TryGetProperty("handoff", out var f) && f.ValueKind == JsonValueKind.Object
            && f.TryGetProperty("object", out var blob) && blob.ValueKind == JsonValueKind.Object
            && !(blob.TryGetProperty("isBinary", out var bin) && bin.ValueKind == JsonValueKind.True))
            handoff = Str(blob, "text");
        var (status, head) = WorkTracks.ReadHandoff(handoff);
        // only the matched session address is kept: the rest of the message is never stored or sent
        return new(name, at.ToUnixTimeMilliseconds(), ahead, behind, WorkTracks.Cut(subject, WorkTracks.SubjectChars), tasks,
            head, status, workAt, WorkTracks.SessionUrl(Str(commit, "message")));
    }

    // ---------------------------------------------------------------- shared

    /// <summary>
    /// The answer's data, and GitHub's errors by top-level alias. A missing HANDOFF.md comes back as an error at
    /// "…target.handoff" with the field null: that only means "no file" and is skipped. An answer without data throws with
    /// GitHub's first message.
    /// </summary>
    private static (JsonElement Data, Dictionary<string, string> ErrorsByAlias) Read(JsonElement root)
    {
        var errorsByAlias = new Dictionary<string, string>(StringComparer.Ordinal);
        string? firstError = null;
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            foreach (var e in errors.EnumerateArray())
            {
                var hasPath = e.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0;
                if (hasPath && p.GetArrayLength() > 1 && p[p.GetArrayLength() - 1] is { ValueKind: JsonValueKind.String } last
                    && last.GetString() == "handoff")
                    continue;
                var msg = Str(e, "message") ?? "GitHub error";
                firstError ??= msg;
                if (hasPath && p[0].ValueKind == JsonValueKind.String && p[0].GetString() is { } alias) errorsByAlias.TryAdd(alias, msg);
            }
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(firstError ?? "GitHub returned no data");
        return (data, errorsByAlias);
    }

    private static WorkTracksRate? Rate(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("rateLimit", out var rl) && rl.ValueKind == JsonValueKind.Object
            ? new(Int(rl, "limit") ?? 0, Int(rl, "remaining") ?? 0, Int(rl, "cost") ?? 0,
                DateTimeOffset.TryParse(Str(rl, "resetAt"), out var reset) ? reset.ToUnixTimeMilliseconds() : 0)
            : null;

    private static (string Owner, string Name) Split(string repo)
    {
        var slash = repo.IndexOf('/');
        return (repo[..slash], repo[(slash + 1)..]);
    }

    /// <summary>
    /// The field GitHub's schema lacks, from an error such as "Field 'file' doesn't exist on type 'Commit'", for the
    /// fields the details request can do without; null otherwise.
    /// </summary>
    internal static string? MissingField(string? message)
    {
        if (message is null || !message.Contains("doesn't exist on type", StringComparison.Ordinal)) return null;
        if (message.Contains("'file'", StringComparison.Ordinal)) return "file";
        if (message.Contains("'compare'", StringComparison.Ordinal)) return "compare";
        return null;
    }

    private static string? Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
