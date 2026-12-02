namespace PhoneBox.Agent;

/// <summary>A branch that has just become blocked (or, already blocked, asks something new).</summary>
public sealed record TrackAlert(string Repo, string Branch, string? Waiting);

/// <summary>
/// Which branches have just become blocked, from one successful poll to the next.
/// <list type="bullet">
/// <item>The first poll after the agent starts only sets the baseline.</item>
/// <item>A branch it has seen before alerts when its state turns to blocked, and when a blocked branch writes a new status
/// line (another "at" or "waiting": a new question). It is remembered by repository and branch also after it drops out
/// of the list (a cap, the window, a failed repository), so one that comes back unchanged stays silent.</item>
/// <item>A branch it has never seen (a new session, or an old one coming into view because the window grew, a cap moved
/// or a repository was added) alerts only when its status, or its last commit without one, is newer than the previous
/// look at its repository: what was blocked long ago is not news.</item>
/// <item>A status that is missing while the branch's last commit is unchanged is a read failure (one field GitHub did not
/// answer), not a change: the memory is kept.</item>
/// </list>
/// </summary>
public sealed class WorkTrackAlerts
{
    private const int MaxRemembered = 10_000;
    /// <summary>Slack for the clocks of the session writing "at", GitHub and this computer.</summary>
    internal const long FreshMargin = 120_000;

    private sealed record Mark(string? State, long? At, string? Waiting, long Tip);

    // branch names are case-sensitive in git: "Fix" and "fix" are two branches; repository names are not
    private readonly Dictionary<string, Mark> _seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _repoSeen = new(StringComparer.OrdinalIgnoreCase);
    private long? _last;

    /// <param name="now">This poll's time (unix ms), for the "is it news" check of branches seen for the first time.</param>
    public List<TrackAlert> Observe(IEnumerable<WorkTracksRepoState> repos, long now)
    {
        // a runaway number of branches: forget them; the freshness check keeps old blocked ones from all alerting again
        if (_seen.Count > MaxRemembered) _seen.Clear();
        var baseline = _last is null;
        var alerts = new List<TrackAlert>();
        foreach (var r in repos)
        {
            if (r.Error is not null) continue; // what GitHub did not return says nothing about its branches
            // since when anything newer is news: this repository's last look, or the previous poll for one new to us
            long? since = _repoSeen.TryGetValue(r.Repo, out var seen) ? seen : _last;
            _repoSeen[r.Repo] = now;
            foreach (var b in r.Branches)
            {
                var key = r.Repo.ToLowerInvariant() + "\n" + b.Name;
                var mark = new Mark(b.Status?.State, b.Status?.At, b.Status?.Waiting, b.LastCommitAt);
                _seen.TryGetValue(key, out var before);
                if (mark.State is null && before is not null && before.Tip == mark.Tip) continue; // same commit: a read failure
                _seen[key] = mark;
                if (baseline || mark.State != "blocked") continue;
                var news = before is null
                    ? since is { } s && (mark.At ?? b.LastCommitAt) > s - FreshMargin
                    : before.State != "blocked" || before.At != mark.At || before.Waiting != mark.Waiting;
                if (news) alerts.Add(new(r.Repo, b.Name, mark.Waiting));
            }
        }
        _last = now;
        return alerts;
    }
}
