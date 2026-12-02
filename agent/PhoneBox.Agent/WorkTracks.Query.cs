using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The one GraphQL request a Work tracks poll makes, and reading its answer. Owners, names and branches travel as GraphQL
/// variables: the query text holds only aliases (r0, r1…) and variable names, so nothing typed in a widget lands in it.
/// </summary>
public static class WorkTracksQuery
{
    internal const int MaxBranches = 30;
    internal const int HistoryDepth = 10;

    /// <summary>Compare: ahead / behind per branch (Ref.compare). Handoff: HANDOFF.md per branch (Commit.file).</summary>
    public sealed record Features(bool Compare = true, bool Handoff = true);

    public static (string Query, List<KeyValuePair<string, string>> Variables) Build(IReadOnlyList<WorkTracksRepo> repos, Features f)
    {
        var vars = new List<KeyValuePair<string, string>>();
        var decl = new List<string>();
        var body = new StringBuilder();
        for (var i = 0; i < repos.Count; i++)
        {
            var r = repos[i];
            vars.Add(new($"o{i}", r.Owner));
            vars.Add(new($"n{i}", r.Name));
            decl.Add($"$o{i}:String!");
            decl.Add($"$n{i}:String!");
            if (f.Compare) { vars.Add(new($"m{i}", r.Main)); decl.Add($"$m{i}:String!"); }
            body.Append($"  r{i}: repository(owner:$o{i}, name:$n{i}) {{\n");
            body.Append($"    refs(refPrefix:\"refs/heads/\", first:{MaxBranches}, orderBy:{{field:TAG_COMMIT_DATE, direction:DESC}}) {{\n");
            body.Append("      totalCount\n      nodes { name\n");
            if (f.Compare) body.Append($"        compare(headRef:$m{i}) {{ aheadBy behindBy }}\n");
            body.Append("        target { ... on Commit { committedDate messageHeadline\n");
            body.Append($"          history(first:{HistoryDepth}) {{ nodes {{ messageHeadline }} }}\n");
            if (f.Handoff) body.Append("          handoff: file(path:\"HANDOFF.md\") { object { ... on Blob { text isBinary } } }\n");
            body.Append("        } } } } }\n");
        }
        var query = $"query({string.Join(", ", decl)}) {{\n  rateLimit {{ limit cost remaining resetAt }}\n{body}}}";
        return (query, vars);
    }

    public sealed record Result(List<WorkTracksRepoState> Repos, WorkTracksRate? Rate);

    /// <summary>
    /// Reads GitHub's answer. A repository GitHub could not return (renamed, no access) gets its own error and the others
    /// still show; an answer without data throws with GitHub's first message.
    /// </summary>
    public static Result Parse(string json, IReadOnlyList<WorkTracksRepo> repos, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var errorsByAlias = new Dictionary<string, string>(StringComparer.Ordinal);
        string? firstError = null;
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            foreach (var e in errors.EnumerateArray())
            {
                // a branch without HANDOFF.md: GitHub answers the file field with null plus an error ("Could not resolve
                // file for path 'HANDOFF.md'") at r0.refs.nodes.N.target.handoff. That is "no file", not a problem.
                if (e.TryGetProperty("path", out var ep) && ep.ValueKind == JsonValueKind.Array && ep.GetArrayLength() > 1
                    && ep[ep.GetArrayLength() - 1] is { ValueKind: JsonValueKind.String } last && last.GetString() == "handoff")
                    continue;
                var msg = Str(e, "message") ?? "GitHub error";
                firstError ??= msg;
                if (e.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0
                    && p[0].ValueKind == JsonValueKind.String && p[0].GetString() is { } alias)
                    errorsByAlias.TryAdd(alias, msg);
            }
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(firstError ?? "GitHub returned no data");

        WorkTracksRate? rate = null;
        if (data.TryGetProperty("rateLimit", out var rl) && rl.ValueKind == JsonValueKind.Object)
            rate = new(Int(rl, "limit") ?? 0, Int(rl, "remaining") ?? 0, Int(rl, "cost") ?? 0,
                DateTimeOffset.TryParse(Str(rl, "resetAt"), out var reset) ? reset.ToUnixTimeMilliseconds() : 0);

        var states = new List<WorkTracksRepoState>();
        for (var i = 0; i < repos.Count; i++)
        {
            var r = repos[i];
            var alias = "r" + i;
            if (!data.TryGetProperty(alias, out var repo) || repo.ValueKind != JsonValueKind.Object)
            {
                states.Add(new(r.FullName, r.Label, r.Project, r.Main, [], false,
                    errorsByAlias.GetValueOrDefault(alias) ?? "GitHub did not return this repository"));
                continue;
            }
            states.Add(ParseRepo(r, repo, now, errorsByAlias.GetValueOrDefault(alias)));
        }
        return new(states, rate);
    }

    private static WorkTracksRepoState ParseRepo(WorkTracksRepo r, JsonElement repo, DateTimeOffset now, string? partialError)
    {
        var since = now - WorkTracks.Window;
        var branches = new List<WorkTrack>();
        var more = false;
        if (repo.TryGetProperty("refs", out var refs) && refs.ValueKind == JsonValueKind.Object
            && refs.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
        {
            DateTimeOffset? previous = null, last = null;
            var sorted = true;
            foreach (var n in nodes.EnumerateArray())
            {
                if (n.ValueKind != JsonValueKind.Object || Str(n, "name") is not { } name) continue;
                if (!n.TryGetProperty("target", out var t) || t.ValueKind != JsonValueKind.Object
                    || !DateTimeOffset.TryParse(Str(t, "committedDate"), out var at)) continue; // not a commit (a tag object)
                if (previous is { } p && at > p) sorted = false;
                previous = at;
                last = at;
                if (name == r.Main || at < since) continue;
                branches.Add(Branch(name, at, n, t, now));
            }
            var returned = nodes.GetArrayLength();
            // cut at the cap: say so while the cut may hide branches in the window (the last one is still recent, or GitHub's
            // order could not be trusted)
            more = Int(refs, "totalCount") is { } total && total > returned && (!sorted || (last is { } l && l >= since));
        }
        branches.Sort((a, b) => b.LastCommitAt.CompareTo(a.LastCommitAt));
        return new(r.FullName, r.Label, r.Project, r.Main, branches, more, partialError);
    }

    private static WorkTrack Branch(string name, DateTimeOffset at, JsonElement node, JsonElement commit, DateTimeOffset now)
    {
        int? ahead = null, behind = null;
        if (node.TryGetProperty("compare", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            // compare() takes this branch as the base and main as the head: main's "ahead" is this branch's "behind"
            behind = Int(c, "aheadBy");
            ahead = Int(c, "behindBy");
        }
        var subjects = new List<string>();
        if (commit.TryGetProperty("history", out var h) && h.ValueKind == JsonValueKind.Object
            && h.TryGetProperty("nodes", out var hn) && hn.ValueKind == JsonValueKind.Array)
            subjects.AddRange(hn.EnumerateArray().Select(x => Str(x, "messageHeadline")).OfType<string>());
        var subject = Str(commit, "messageHeadline") ?? subjects.FirstOrDefault() ?? "";
        // the branch's own commits only: the newest "ahead" ones (just the tip when the comparison is unknown)
        var own = subjects.Take(Math.Clamp(ahead ?? 1, 0, HistoryDepth));
        var tasks = WorkTracks.TaskIds(name).Concat(own.SelectMany(WorkTracks.TaskIds)).Distinct(StringComparer.Ordinal).ToList();
        string? handoff = null;
        if (commit.TryGetProperty("handoff", out var f) && f.ValueKind == JsonValueKind.Object
            && f.TryGetProperty("object", out var blob) && blob.ValueKind == JsonValueKind.Object
            && !(blob.TryGetProperty("isBinary", out var bin) && bin.ValueKind == JsonValueKind.True))
            handoff = Str(blob, "text");
        return new(name, at.ToUnixTimeMilliseconds(), ahead, behind, WorkTracks.Cut(subject, WorkTracks.SubjectChars), tasks,
            WorkTracks.HandoffHead(handoff), now - at > WorkTracks.StaleAfter);
    }

    /// <summary>
    /// The field GitHub's schema lacks, from an error such as "Field 'file' doesn't exist on type 'Commit'", for the
    /// fields this query can do without; null otherwise.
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
