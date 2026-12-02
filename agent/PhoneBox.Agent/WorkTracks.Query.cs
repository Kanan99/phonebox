using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The two GraphQL requests of a Work tracks poll, and reading their answers.
/// <list type="number">
/// <item>Discovery: the signed-in account's repositories (its own and its organisations'), newest push first, plus every
/// repository a widget lists; for each, its default branch, last push, and the name and date of up to 100 branches. Cheap,
/// and it does not depend on GitHub's branch order (which ignores commit dates for branches).</item>
/// <item>Details, only for the branches with commits in the window: ahead / behind, recent commit subjects, HANDOFF.md,
/// the branch's latest pull request and its tip's CI state.</item>
/// </list>
/// Owners, names and branches travel as GraphQL variables: the query text holds only aliases and variable names.
/// </summary>
public static class WorkTracksQuery
{
    internal const int DiscoverRepos = 30;
    /// <summary>With collaborator repositories as well: more, so they do not crowd the account's own out.</summary>
    internal const int DiscoverReposWithCollaborators = 40;
    internal const int BranchesListed = 100;
    /// <summary>A repository with more branches is read in further pages of 100 (one request per page), this many in all.</summary>
    internal const int MaxBranchPages = 3;
    internal const int MaxBranchesPerRepo = 50;
    internal const int MaxBranches = 150;
    internal const int HistoryDepth = 10;

    /// <summary>
    /// Compare: ahead / behind per branch (Ref.compare). Handoff: HANDOFF.md per branch (Commit.file). Pr: the branch's
    /// latest pull request (Ref.associatedPullRequests) and its tip's CI state (Commit.statusCheckRollup).
    /// </summary>
    public sealed record Features(bool Compare = true, bool Handoff = true, bool Pr = true);

    private const string PrOrder = "orderBy:{field:UPDATED_AT, direction:DESC}";
    private const string PrFields = "number state isDraft reviewDecision repository { nameWithOwner }";
    private static readonly HashSet<string> PrStates = new(StringComparer.Ordinal) { "OPEN", "MERGED", "CLOSED" };
    private static readonly HashSet<string> Reviews = new(StringComparer.Ordinal) { "APPROVED", "CHANGES_REQUESTED", "REVIEW_REQUIRED" };
    private static readonly HashSet<string> CiStates = new(StringComparer.Ordinal) { "SUCCESS", "FAILURE", "ERROR", "PENDING", "EXPECTED" };

    /// <summary>
    /// A repository as discovery saw it; Branches: (name, tip commit date) of every listed branch. More: GitHub has
    /// branches beyond those; Cursor: where the next page of them starts (null once no further page will be asked).
    /// </summary>
    public sealed record RepoInfo(string Repo, string? Main, DateTimeOffset? PushedAt, bool Archived,
        IReadOnlyList<(string Name, DateTimeOffset At)> Branches, bool More, string? Error, string? Cursor = null);

    public sealed record Discovery(string? Viewer, List<RepoInfo> Repos, WorkTracksRate? Rate);

    /// <summary>The branches whose details are asked for, per repository (newest first, after the caps).</summary>
    public sealed record Pick(RepoInfo Repo, IReadOnlyList<string> Branches, int Hidden);

    private const string RefsFields = """
        nameWithOwner pushedAt isArchived defaultBranchRef { name }
              refs(refPrefix:"refs/heads/", first:100) { totalCount pageInfo { hasNextPage endCursor } nodes { name target { ... on Commit { committedDate } } } }
        """;

    // ---------------------------------------------------------------- 1. discovery

    /// <param name="collaborators">Also the repositories the account collaborates on (others' repositories it was added to).</param>
    /// <param name="viewerRepos">The account's own repositories too (only a widget showing Other can use them); without, only
    /// the listed repositories and the account's login.</param>
    public static (string Query, List<KeyValuePair<string, string>> Variables) BuildDiscovery(IReadOnlyList<string> listed, bool collaborators = false,
        bool viewerRepos = true)
    {
        var vars = new List<KeyValuePair<string, string>>();
        var decl = new List<string>();
        var body = new StringBuilder();
        var (first, affiliations) = collaborators
            ? (DiscoverReposWithCollaborators, "OWNER, ORGANIZATION_MEMBER, COLLABORATOR") : (DiscoverRepos, "OWNER, ORGANIZATION_MEMBER");
        if (viewerRepos)
        {
            body.Append($"  viewer {{ login\n    repositories(first:{first}, ownerAffiliations:[{affiliations}], orderBy:{{field:PUSHED_AT, direction:DESC}}) {{\n");
            body.Append($"      nodes {{ {RefsFields} }} }} }}\n");
        }
        else body.Append("  viewer { login }\n");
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
        var (data, errorsByAlias, _) = Read(doc.RootElement);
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
        var (more, cursor) = ReadRefs(n, branches, 0);
        return new(name, main, pushed, n.TryGetProperty("isArchived", out var a) && a.ValueKind == JsonValueKind.True, branches, more, null, cursor);
    }

    /// <summary>
    /// Adds a refs page's branches; More: GitHub has more; Cursor: the next page's start, null when there is none (or no
    /// cursor came back). <paramref name="before"/>: the branches read in earlier pages, for the totalCount check.
    /// </summary>
    private static (bool More, string? Cursor) ReadRefs(JsonElement repo, List<(string, DateTimeOffset)> branches, int before)
    {
        if (!repo.TryGetProperty("refs", out var refs) || refs.ValueKind != JsonValueKind.Object
            || !refs.TryGetProperty("nodes", out var rn) || rn.ValueKind != JsonValueKind.Array)
            return (false, null);
        foreach (var b in rn.EnumerateArray())
            if (Str(b, "name") is { } bn && b.TryGetProperty("target", out var t) && DateTimeOffset.TryParse(Str(t, "committedDate"), out var at))
                branches.Add((bn, at));
        // GitHub's pageInfo decides; the count only when it is missing (an older answer)
        if (refs.TryGetProperty("pageInfo", out var pi) && pi.ValueKind == JsonValueKind.Object
            && pi.TryGetProperty("hasNextPage", out var h) && h.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return h.ValueKind == JsonValueKind.True ? (true, Str(pi, "endCursor")) : (false, null);
        return (Int(refs, "totalCount") is { } total && total > before + rn.GetArrayLength(), null);
    }

    // ---------------------------------------------------------------- 1b. more branches

    /// <summary>The next page of branches of each repository (each with its Cursor), the cursor as a variable too.</summary>
    public static (string Query, List<KeyValuePair<string, string>> Variables) BuildMoreRefs(IReadOnlyList<RepoInfo> repos)
    {
        var vars = new List<KeyValuePair<string, string>>();
        var decl = new List<string>();
        var body = new StringBuilder();
        for (var i = 0; i < repos.Count; i++)
        {
            var (owner, name) = Split(repos[i].Repo);
            vars.Add(new($"o{i}", owner));
            vars.Add(new($"n{i}", name));
            vars.Add(new($"c{i}", repos[i].Cursor ?? ""));
            decl.Add($"$o{i}:String!");
            decl.Add($"$n{i}:String!");
            decl.Add($"$c{i}:String!");
            body.Append($"  m{i}: repository(owner:$o{i}, name:$n{i}) {{ refs(refPrefix:\"refs/heads/\", first:{BranchesListed}, after:$c{i}) {{ totalCount pageInfo {{ hasNextPage endCursor }} nodes {{ name target {{ ... on Commit {{ committedDate }} }} }} }} }}\n");
        }
        return ($"query({string.Join(", ", decl)}) {{\n  rateLimit {{ limit cost remaining resetAt }}\n{body}}}", vars);
    }

    /// <summary>
    /// The repositories with their next page added. One GitHub did not answer keeps what it had, still More, and no
    /// cursor (it is not asked again in this poll); Error: GitHub's first message about one, null without.
    /// </summary>
    public static (List<RepoInfo> Repos, WorkTracksRate? Rate, string? Error) ParseMoreRefs(string json, IReadOnlyList<RepoInfo> repos)
    {
        using var doc = JsonDocument.Parse(json);
        var (data, errorsByAlias, _) = Read(doc.RootElement);
        var outList = new List<RepoInfo>(repos.Count);
        string? error = null;
        for (var i = 0; i < repos.Count; i++)
        {
            var r = repos[i];
            // a page only when its refs came back: refs is nullable, and a failure there leaves "mN": { "refs": null }
            if (data.TryGetProperty("m" + i, out var m) && m.ValueKind == JsonValueKind.Object
                && m.TryGetProperty("refs", out var refs) && refs.ValueKind == JsonValueKind.Object)
            {
                var branches = new List<(string, DateTimeOffset)>(r.Branches);
                var (more, cursor) = ReadRefs(m, branches, r.Branches.Count);
                outList.Add(r with { Branches = branches, More = more, Cursor = cursor });
            }
            else
            {
                error ??= errorsByAlias.GetValueOrDefault("m" + i) ?? "GitHub did not return the next page of branches";
                outList.Add(r with { Cursor = null });
            }
        }
        return (outList, Rate(data), error);
    }

    /// <summary>
    /// What to show: listed repositories always; others (only while <paramref name="others"/>, i.e. a widget shows Other)
    /// when pushed (or with a branch commit) in the window and not archived. Branches: those with commits in the window
    /// other than the default one, newest first, at most <see cref="MaxBranchesPerRepo"/> per repository and
    /// <see cref="MaxBranches"/> in all. Listed repositories take the budget first, so busy unlisted ones cannot crowd
    /// a section's branches out.
    /// </summary>
    /// <summary>
    /// An unlisted repository can be shown: pushed in the window or with a branch commit in it (a branch commit is never
    /// newer than the repository's last push, so further pages cannot make an older one active).
    /// </summary>
    internal static bool Active(RepoInfo r, DateTimeOffset since) =>
        (r.PushedAt is { } p && p >= since) || r.Branches.Any(b => b.At >= since && b.Name != r.Main);

    public static List<Pick> Choose(IEnumerable<RepoInfo> repos, IReadOnlyCollection<string> listed, DateTimeOffset now, int days, bool others = true)
    {
        var since = now - TimeSpan.FromDays(days);
        var isListed = new HashSet<string>(listed, StringComparer.OrdinalIgnoreCase);
        var picks = new List<Pick>();
        var budget = MaxBranches;
        foreach (var r in repos.OrderByDescending(r => isListed.Contains(r.Repo)).ThenByDescending(r => r.PushedAt ?? DateTimeOffset.MinValue))
        {
            var recent = r.Branches.Where(b => b.At >= since && b.Name != r.Main).OrderByDescending(b => b.At).Select(b => b.Name).ToList();
            var active = Active(r, since);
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
                // the pull request under an alias of its own: associatedPullRequests is never null in GitHub's schema, so
                // an error there (a token without pull request access) nulls the ref around it, and that must not be bK
                if (f.Pr)
                {
                    body.Append($"    p{k}: ref(qualifiedName:$r{i}_{k}) {{\n");
                    body.Append($"      prOpen: associatedPullRequests(first:1, states:[OPEN], {PrOrder}) {{ nodes {{ {PrFields} }} }}\n");
                    body.Append($"      prLast: associatedPullRequests(first:1, {PrOrder}) {{ nodes {{ {PrFields} }} }}\n");
                    body.Append("      target { ... on Commit { statusCheckRollup { state } } } }\n");
                }
            }
            body.Append("  }\n");
        }
        return ($"query({string.Join(", ", decl)}) {{\n  rateLimit {{ limit cost remaining resetAt }}\n{body}}}", vars);
    }

    /// <summary>
    /// Reads the details answer into one state per picked repository (a branch deleted since discovery is left out).
    /// PrError: GitHub's first error about a branch's pull request (the branch itself is kept, without one), null without.
    /// </summary>
    /// <param name="taskPrefixes">The task id prefixes to look for (the widgets' together); null: the defaults.</param>
    public static (List<WorkTracksRepoState> Repos, WorkTracksRate? Rate, string? PrError) ParseDetails(string? json, IReadOnlyList<Pick> picks,
        IReadOnlyCollection<string>? taskPrefixes = null)
    {
        JsonDocument? doc = json is null ? null : JsonDocument.Parse(json);
        try
        {
            JsonElement data = default;
            var errorsByAlias = new Dictionary<string, string>();
            string? prError = null;
            if (doc is not null) (data, errorsByAlias, prError) = Read(doc.RootElement);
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
                                branches.Add(Branch(p.Branches[k], at, b, t, repo.TryGetProperty("p" + k, out var pr) ? pr : default, taskPrefixes));
                    }
                    else error ??= errorsByAlias.GetValueOrDefault("d" + i) ?? "GitHub did not return this repository's branches";
                }
                branches.Sort((a, b) => b.LastCommitAt.CompareTo(a.LastCommitAt));
                states.Add(new(p.Repo.Repo, p.Repo.Main, p.Repo.PushedAt?.ToUnixTimeMilliseconds(), branches, p.Hidden, p.Repo.More, error,
                    p.Repo.Branches.Count));
            }
            return (states, doc is null ? null : Rate(data), prError);
        }
        finally { doc?.Dispose(); }
    }

    private static WorkTrack Branch(string name, DateTimeOffset at, JsonElement node, JsonElement commit, JsonElement prRef,
        IReadOnlyCollection<string>? taskPrefixes)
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
        var tasks = WorkTracks.TaskIds(name, taskPrefixes).Concat(own.SelectMany(s => WorkTracks.TaskIds(s, taskPrefixes)))
            .Distinct(StringComparer.Ordinal).ToList();
        string? handoff = null;
        if (commit.TryGetProperty("handoff", out var f) && f.ValueKind == JsonValueKind.Object
            && f.TryGetProperty("object", out var blob) && blob.ValueKind == JsonValueKind.Object
            && !(blob.TryGetProperty("isBinary", out var bin) && bin.ValueKind == JsonValueKind.True))
            handoff = Str(blob, "text");
        var (status, head) = WorkTracks.ReadHandoff(handoff);
        // only the matched session address is kept: the rest of the message is never stored or sent
        return new(name, at.ToUnixTimeMilliseconds(), ahead, behind, WorkTracks.Cut(subject, WorkTracks.SubjectChars), tasks,
            head, status, workAt, WorkTracks.SessionUrl(Str(commit, "message")), PullRequest(prRef));
    }

    /// <summary>
    /// The ref's pull request (pK): its latest open one, else its latest of any state, with the tip's CI state; null
    /// without one or with a value outside GitHub's own set. An open one comes first, so a closed one touched later (a
    /// comment, a bot) cannot hide it.
    /// </summary>
    private static TrackPr? PullRequest(JsonElement prRef)
    {
        if (prRef.ValueKind != JsonValueKind.Object) return null;
        static JsonElement? First(JsonElement r, string alias) =>
            r.TryGetProperty(alias, out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("nodes", out var n)
                && n.ValueKind == JsonValueKind.Array && n.GetArrayLength() > 0 ? n[0] : null;
        if ((First(prRef, "prOpen") ?? First(prRef, "prLast")) is not { } pr) return null;
        if (Int(pr, "number") is not { } number || number <= 0 || Str(pr, "state") is not { } state || !PrStates.Contains(state))
            return null;
        var repo = pr.TryGetProperty("repository", out var r) ? Str(r, "nameWithOwner") : null;
        if (!WorkTracks.ValidRepo(repo)) return null; // the phone opens github.com/<repo>/pull/<number>: only a real owner/name
        var review = Str(pr, "reviewDecision") is { } rv && Reviews.Contains(rv) ? rv : null;
        var ci = prRef.TryGetProperty("target", out var tip) && tip.ValueKind == JsonValueKind.Object
            && tip.TryGetProperty("statusCheckRollup", out var roll) && Str(roll, "state") is { } cs && CiStates.Contains(cs) ? cs : null;
        return new(repo!, number, state, pr.TryGetProperty("isDraft", out var d) && d.ValueKind == JsonValueKind.True, review, ci);
    }

    // ---------------------------------------------------------------- shared

    /// <summary>
    /// The answer's data, and GitHub's errors by top-level alias. A missing HANDOFF.md comes back as an error at
    /// "…target.handoff" with the field null: that only means "no file" and is skipped. An error inside a branch's pull
    /// request alias ("dN", "pK", …) is returned apart, as PrError. An answer without data throws with GitHub's first message.
    /// </summary>
    private static (JsonElement Data, Dictionary<string, string> ErrorsByAlias, string? PrError) Read(JsonElement root)
    {
        var errorsByAlias = new Dictionary<string, string>(StringComparer.Ordinal);
        string? firstError = null, prError = null;
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            foreach (var e in errors.EnumerateArray())
            {
                var hasPath = e.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0;
                // "no such file" is an execution error, its path starting at an alias (dN); a validation error of the same
                // field ("Field 'file' doesn't exist on type 'Commit'") has a path starting at "query" and must reach MissingField
                var validation = hasPath && p[0] is { ValueKind: JsonValueKind.String } p0 && p0.GetString() == "query";
                if (hasPath && !validation && p.GetArrayLength() > 1 && p[p.GetArrayLength() - 1] is { ValueKind: JsonValueKind.String } last
                    && last.GetString() == "handoff")
                    continue;
                var msg = Str(e, "message") ?? "GitHub error";
                firstError ??= msg;
                if (hasPath && !validation && p.GetArrayLength() > 1 && p[1] is { ValueKind: JsonValueKind.String } second
                    && second.GetString() is ['p', .. var k] && k.Length > 0 && k.All(char.IsAsciiDigit))
                { prError ??= msg; continue; }
                if (hasPath && p[0].ValueKind == JsonValueKind.String && p[0].GetString() is { } alias) errorsByAlias.TryAdd(alias, msg);
            }
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(firstError ?? "GitHub returned no data");
        return (data, errorsByAlias, prError);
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
    /// The part GitHub's schema lacks, from an error such as "Field 'file' doesn't exist on type 'Commit'" (or an
    /// argument it does not take or a value it does not know, which GitHub names by the field's alias: "Field 'prOpen'
    /// doesn't accept argument 'states'"), for the parts the details request can do without: "file", "compare" or "pr";
    /// null otherwise.
    /// </summary>
    internal static string? MissingField(string? message)
    {
        if (message is null || !(message.Contains("doesn't exist on type", StringComparison.Ordinal)
            || message.Contains("doesn't accept argument", StringComparison.Ordinal)
            || message.Contains("has an invalid value", StringComparison.Ordinal))) return null;
        if (message.Contains("'file'", StringComparison.Ordinal)) return "file";
        if (message.Contains("'compare'", StringComparison.Ordinal)) return "compare";
        foreach (var f in (string[])["'associatedPullRequests'", "'prOpen'", "'prLast'", "'statusCheckRollup'", "'reviewDecision'", "'isDraft'"])
            if (message.Contains(f, StringComparison.Ordinal)) return "pr";
        return null;
    }

    private static string? Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
