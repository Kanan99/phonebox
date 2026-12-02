using System.Diagnostics;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Recent work across the user's GitHub repositories, through the GitHub CLI (gh) the way <see cref="GitHubMonitor"/>
/// reads pull requests: every 3 minutes, only while an enabled page has a Work tracks widget, two GraphQL requests (see
/// <see cref="WorkTracksQuery"/>). GitHub's rate limit is read from each answer: below a tenth of it the next poll waits
/// for the reset; failures back off from 3 minutes to an hour. The phone reads the last snapshot through /api/work/tracks.
/// </summary>
public sealed class WorkTracksMonitor : BackgroundService
{
    internal sealed record GhAnswer(int ExitCode, string Output, string Error);

    internal static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);
    /// <summary>Refresh (Wake) or a changed list polls at once, but never twice within this.</summary>
    internal static readonly TimeSpan MinGap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(15);

    private readonly ConfigStore _config;
    private readonly ILogger<WorkTracksMonitor> _log;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<GhAnswer>> _gh;
    private readonly TimeProvider _time;
    private readonly PushStore? _push;
    private readonly WorkTrackAlerts _alerts = new();

    private volatile WorkTracksSnapshot? _snap;
    private WorkTracksQuery.Features _features = new();
    private readonly List<string> _featureNotes = [];
    private DateTimeOffset _nextPoll = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPoll = DateTimeOffset.MinValue;
    private string _polledKey = "";
    private int _failures;
    private List<string> _taskPrefixes = [.. WorkTracks.DefaultTaskPrefixes];

    public WorkTracksMonitor(ConfigStore config, PushStore push, ILogger<WorkTracksMonitor> log) : this(config, log, RunGh, TimeProvider.System, push) { }

    internal WorkTracksMonitor(ConfigStore config, ILogger<WorkTracksMonitor> log,
        Func<IReadOnlyList<string>, CancellationToken, Task<GhAnswer>> gh, TimeProvider time, PushStore? push = null)
    {
        _config = config;
        _log = log;
        _gh = gh;
        _time = time;
        _push = push;
    }

    internal DateTimeOffset NextPoll => _nextPoll;
    internal WorkTracksSnapshot? Raw => _snap;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(4000, ct);
        var seenWake = Wake.Count;
        while (!ct.IsCancellationRequested)
        {
            var wake = Wake.Pending;
            var woke = Wake.Count != seenWake;
            seenWake = Wake.Count;
            try { if (Due(woke)) await PollSafelyAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogDebug("work tracks: {Msg}", ex.Message); }
            await Wake.Delay(CheckEvery, ct, wake);
        }
    }

    /// <summary>A poll is due on its schedule, after a refresh, or when the listed repositories or the window changed.</summary>
    internal bool Due(bool woke)
    {
        var cfg = _config.Get();
        if (!WorkTracks.WidgetWanted(cfg)) return false;
        var now = _time.GetUtcNow();
        if (now >= _nextPoll) return true;
        if (now - _lastPoll < MinGap) return false;
        return woke || Key(cfg) != _polledKey;
    }

    // the task prefixes too: the ids are found by the agent, so new prefixes need a new poll
    private static string Key(AgentConfig cfg) =>
        WorkTracks.Days(cfg) + "|" + string.Join(",", WorkTracks.Sections(cfg).Listed.Select(r => r.ToLowerInvariant()))
        + "|" + string.Join(",", WorkTracks.TaskPrefixes(cfg)) + "|" + WorkTracks.CollaboratorsWanted(cfg) + "|" + WorkTracks.OtherWanted(cfg);

    private sealed record Asked(string? Body, string? Failure, bool RateLimited);

    private async Task<Asked> Ask(string query, List<KeyValuePair<string, string>> vars, CancellationToken ct)
    {
        var args = new List<string> { "api", "graphql", "-f", "query=" + query };
        foreach (var v in vars) { args.Add("-f"); args.Add(v.Key + "=" + v.Value); } // -f: always a string, never @file
        GhAnswer answer;
        try { answer = await _gh(args, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new(null, ex.Message, false); }
        // gh exits 1 when the answer has "errors", but the body still has the data of the parts that worked
        var body = answer.Output.TrimStart();
        if (body.StartsWith('{')) return new(body, null, false);
        return new(null, "gh: " + (answer.Error.Trim().Split('\n')[0] is { Length: > 0 } e ? e : "exit code " + answer.ExitCode),
            IsRateLimit(answer.Error));
    }

    /// <summary>
    /// A poll whose unexpected errors (not GitHub's: those are handled inside) count as a failed poll: shown under "!"
    /// with the last list kept, backed off like any failure, and logged as a warning. Without this, a bug left "Asking
    /// GitHub…" on the widget for ever and polled again every 15 seconds.
    /// </summary>
    internal async Task PollSafelyAsync(CancellationToken ct)
    {
        var keyBefore = _polledKey;
        try { await PollAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "work tracks: the poll failed");
            var now = _time.GetUtcNow();
            List<string> errors = [];
            try
            {
                var cfg = _config.Get();
                errors = WorkTracks.Sections(cfg).Errors;
                // only when the poll failed before recording the list it read: otherwise Due would see an unpolled list
                // and ask again within 15 seconds. A key it did record stays, so an edit saved meanwhile is still polled.
                if (_polledKey == keyBefore) _polledKey = Key(cfg);
            }
            catch (Exception) { }
            _lastPoll = now;
            Fail(now, errors, "Unexpected error: " + WorkTracks.Cut(ex.Message, 160), false);
        }
    }

    /// <summary>One poll: discovery, then the details of the branches in the window (again without a field GitHub lacks).</summary>
    internal async Task PollAsync(CancellationToken ct)
    {
        var cfg = _config.Get();
        var (_, listed, configErrors) = WorkTracks.Sections(cfg);
        var days = WorkTracks.Days(cfg);
        _taskPrefixes = WorkTracks.TaskPrefixes(cfg);
        var now = _time.GetUtcNow();
        _lastPoll = now;
        _polledKey = Key(cfg);

        // without Other, only the listed repositories are asked for: the account's others could not be shown
        var (q1, v1) = WorkTracksQuery.BuildDiscovery(listed, WorkTracks.CollaboratorsWanted(cfg), viewerRepos: WorkTracks.OtherWanted(cfg));
        var a1 = await Ask(q1, v1, ct);
        if (a1.Body is null) { Fail(now, configErrors, a1.Failure, a1.RateLimited); return; }
        WorkTracksQuery.Discovery found;
        try { found = WorkTracksQuery.ParseDiscovery(a1.Body, listed); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
        { Fail(now, configErrors, ex.Message, IsRateLimit(ex.Message)); return; }

        var rate = found.Rate;
        var others = WorkTracks.OtherWanted(cfg);
        List<string> pollNotes = [];
        var repos = await MoreBranches(found.Repos, listed, others, now - TimeSpan.FromDays(days), pollNotes, r => rate = r ?? rate, ct);
        var picks = WorkTracksQuery.Choose(repos, listed, now, days, others);
        List<WorkTracksRepoState>? states = null;
        string? prError = null;
        if (!picks.Any(p => p.Branches.Count > 0)) states = WorkTracksQuery.ParseDetails(null, picks).Repos;
        // one more attempt than there are parts to drop: GitHub names one missing field per answer
        for (var attempt = 0; states is null && attempt < 4; attempt++)
        {
            var (q2, v2) = WorkTracksQuery.BuildDetails(picks, _features);
            var a2 = await Ask(q2, v2, ct);
            // GitHub's own time limit (about 10 s) answers with JSON ("data": null, "… the result of a timeout"): a timeout too
            var slow = a2.Body is null ? IsTimeout(a2.Failure) : false;
            if (a2.Body is not null && !slow)
            {
                try { WorkTracksQuery.ParseDetails(a2.Body, []); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
                { slow = WorkTracksQuery.MissingField(ex.Message) is null && IsTimeout(ex.Message); }
            }
            if (slow && picks.Count(p => p.Branches.Count > 0) > 1)
            {
                // one big request too slow for gh's 30 seconds: each repository on its own, so a slow one costs only itself
                pollNotes.Add("GitHub was slow: the branches were read one repository at a time");
                var each = await DetailsPerRepo(picks, r => rate = r ?? rate, ct);
                // nothing came back (or GitHub's limit was hit): a failed poll, keeping the last list and backing off
                if (each.Failure is not null) { Fail(now, configErrors, each.Failure, each.RateLimited); return; }
                (states, prError) = (each.States, each.PrError);
                break;
            }
            if (a2.Body is null) { Fail(now, configErrors, a2.Failure, a2.RateLimited); return; }
            try
            {
                var (parsed, r2, pe) = WorkTracksQuery.ParseDetails(a2.Body, picks, _taskPrefixes);
                states = parsed;
                prError = pe;
                rate = r2 ?? rate;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
            {
                switch (WorkTracksQuery.MissingField(ex.Message))
                {
                    case "file" when _features.Handoff:
                        _features = _features with { Handoff = false };
                        _featureNotes.Add("HANDOFF.md lines and track status are off: GitHub's API has no Commit.file here");
                        continue;
                    case "compare" when _features.Compare:
                        _features = _features with { Compare = false };
                        _featureNotes.Add("Ahead / behind is off: GitHub's API has no Ref.compare here");
                        continue;
                    case "pr" when _features.Pr:
                        _features = _features with { Pr = false };
                        _featureNotes.Add("Pull requests and CI are off: GitHub's API here lacks a field they need");
                        continue;
                }
                Fail(now, configErrors, ex.Message, IsRateLimit(ex.Message));
                return;
            }
        }
        if (states is null) { Fail(now, configErrors, "GitHub request failed", false); return; }
        _failures = 0;
        // a pull request GitHub would not give (most often a token without pull request access): the branches stay, said once
        List<string> notes = [.. _featureNotes, .. pollNotes];
        if (prError is not null) notes.Add("Pull requests: GitHub answered " + WorkTracks.Cut(prError, 160));
        _snap = new(states, configErrors, notes, now.ToUnixTimeMilliseconds(), null, rate, found.Viewer, days);
        _nextPoll = NextAfterSuccess(now, rate);
        Alert(cfg, _alerts.Observe(states, now.ToUnixTimeMilliseconds()));
    }

    /// <summary>
    /// The tracks that have just become blocked, as one notification on the phone (several at once are grouped). The
    /// tracker runs whatever the option says, so turning alerts on does not set off everything already blocked. The
    /// phone shows it like a webhook notify (a banner, and a buzz); the screen is woken except at night (23:00 to 07:00
    /// on this computer's clock) unless a widget asks for that too.
    /// </summary>
    private void Alert(AgentConfig cfg, List<TrackAlert> alerts)
    {
        if (alerts.Count == 0 || _push is null || !WorkTracks.AlertsWanted(cfg)) return;
        var sectionOf = WorkTracks.SectionOf(cfg);
        string Line(TrackAlert a) => (sectionOf.TryGetValue(a.Repo, out var s) ? s : "Other") + " · " + a.Branch
            + (a.Waiting is { Length: > 0 } w ? ": " + w : "");
        var title = alerts.Count == 1 ? "Work tracks: needs you" : $"{alerts.Count} work tracks need you";
        var text = string.Join("; ", alerts.Take(5).Select(Line)) + (alerts.Count > 5 ? $"; +{alerts.Count - 5} more" : "");
        var hour = _time.GetLocalNow().Hour;
        var wake = hour is >= 7 and < 23 || WorkTracks.AlertNightWanted(cfg);
        _push.Emit("notify", JsonSerializer.SerializeToElement(new { title, text, level = "warn", wake, seconds = 12 }));
        _log.LogInformation("work tracks: {Count} track(s) need you", alerts.Count);
    }

    /// <summary>
    /// The further pages of branches of the repositories with more than 100 that a widget may show (listed ones, others
    /// only while a widget shows Other and not archived): one request per page for all of them, up to
    /// <see cref="WorkTracksQuery.MaxBranchPages"/> pages in all. A failed page keeps what was read and says so; it never
    /// fails the poll.
    /// </summary>
    private async Task<List<WorkTracksQuery.RepoInfo>> MoreBranches(List<WorkTracksQuery.RepoInfo> repos, List<string> listed, bool others,
        DateTimeOffset since, List<string> notes, Action<WorkTracksRate?> onRate, CancellationToken ct)
    {
        var isListed = new HashSet<string>(listed, StringComparer.OrdinalIgnoreCase);
        var all = new List<WorkTracksQuery.RepoInfo>(repos);
        var noted = false;
        for (var page = 1; page < WorkTracksQuery.MaxBranchPages; page++)
        {
            // an unlisted repository only when it can be shown (Choose's rule): an old one is never paged every poll
            var more = all.Select((r, i) => (r, i)).Where(x => x.r.Cursor is not null && x.r.Error is null
                && (isListed.Contains(x.r.Repo) || (others && !x.r.Archived && WorkTracksQuery.Active(x.r, since)))).ToList();
            if (more.Count == 0) break;
            var (q, v) = WorkTracksQuery.BuildMoreRefs(more.Select(x => x.r).ToList());
            var a = await Ask(q, v, ct);
            string? error;
            List<WorkTracksQuery.RepoInfo> next;
            if (a.Body is null) { error = a.Failure; next = more.Select(x => x.r with { Cursor = null }).ToList(); }
            else
            {
                try { (next, var rate, error) = WorkTracksQuery.ParseMoreRefs(a.Body, more.Select(x => x.r).ToList()); onRate(rate); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
                { error = ex.Message; next = more.Select(x => x.r with { Cursor = null }).ToList(); }
            }
            for (var k = 0; k < more.Count; k++) all[more[k].i] = next[k];
            // a repository GitHub did not answer has lost its cursor; the others go on to their next page
            if (error is not null && !noted) { notes.Add("More than 100 branches: " + WorkTracks.Cut(error, 160)); noted = true; }
        }
        return all;
    }

    private sealed record PerRepo(List<WorkTracksRepoState> States, string? PrError, string? Failure, bool RateLimited);

    /// <summary>
    /// The details of each picked repository in a request of its own, after the request for all of them timed out. After
    /// two more timeouts the rest are not asked: they show "GitHub timed out", and the poll succeeds with what was read.
    /// Failure (the poll fails, keeping the last list): no repository answered, or GitHub's rate limit was hit (no more
    /// requests then, and the next poll waits for the reset).
    /// </summary>
    private async Task<PerRepo> DetailsPerRepo(List<WorkTracksQuery.Pick> picks, Action<WorkTracksRate?> onRate, CancellationToken ct)
    {
        var states = new List<WorkTracksRepoState>();
        string? prError = null, firstFailure = null;
        var timeouts = 0;
        var answered = 0;
        foreach (var pick in picks)
        {
            WorkTracksRepoState Empty(string? error) => WorkTracksQuery.ParseDetails(null, [pick]).Repos[0] is var s && error is not null
                ? s with { Error = s.Error ?? error } : s;
            if (pick.Branches.Count == 0) { states.Add(Empty(null)); continue; }
            if (timeouts >= 2) { states.Add(Empty("GitHub timed out")); continue; }
            var (q, v) = WorkTracksQuery.BuildDetails([pick], _features);
            var a = await Ask(q, v, ct);
            if (a.Body is null)
            {
                firstFailure ??= a.Failure ?? "GitHub request failed";
                if (a.RateLimited || IsRateLimit(a.Failure)) return new(states, prError, a.Failure ?? "GitHub rate limit", true);
                if (IsTimeout(a.Failure)) timeouts++;
                states.Add(Empty(a.Failure ?? "GitHub request failed"));
                continue;
            }
            try
            {
                var (parsed, rate, pe) = WorkTracksQuery.ParseDetails(a.Body, [pick], _taskPrefixes);
                states.Add(parsed[0]);
                onRate(rate);
                prError ??= pe;
                answered++;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
            {
                firstFailure ??= ex.Message;
                if (IsRateLimit(ex.Message)) return new(states, prError, ex.Message, true);
                if (IsTimeout(ex.Message)) timeouts++;
                states.Add(Empty(ex.Message));
            }
        }
        return new(states, prError, answered == 0 ? firstFailure ?? "GitHub timed out" : null, false);
    }

    /// <summary>
    /// A request too slow: gh's own 30 seconds (ToolProcess's TimeoutException, "gh timed out"), or GitHub's limit, which
    /// answers "… This may be the result of a timeout …", "We couldn't respond to your request in time", or a 502 / 504.
    /// </summary>
    internal static bool IsTimeout(string? failure) => failure is not null && (failure.Contains("timed out", StringComparison.OrdinalIgnoreCase)
        || failure.Contains("result of a timeout", StringComparison.OrdinalIgnoreCase)
        || failure.Contains("respond to your request in time", StringComparison.OrdinalIgnoreCase)
        || failure.Contains("HTTP 502", StringComparison.Ordinal) || failure.Contains("HTTP 504", StringComparison.Ordinal));

    private void Fail(DateTimeOffset now, List<string> configErrors, string? failure, bool rateLimited)
    {
        _failures++;
        var wait = TimeSpan.FromMinutes(Math.Min(MaxBackoff.TotalMinutes, PollEvery.TotalMinutes * Math.Pow(2, _failures - 1)));
        if (rateLimited && _snap?.Rate is { ResetAt: > 0 } r)
        {
            var reset = DateTimeOffset.FromUnixTimeMilliseconds(r.ResetAt) - now;
            if (reset > wait) wait = reset < MaxBackoff ? reset : MaxBackoff;
        }
        _nextPoll = now + wait;
        _log.LogDebug("work tracks: {Msg}; next poll in {Wait}", failure, wait);
        var kept = _snap ?? new([], [], [], null, null, null, null, WorkTracks.DefaultDays);
        _snap = kept with { ConfigErrors = configErrors, Error = failure ?? "GitHub request failed" };
    }

    /// <summary>3 minutes; while less than a tenth of the hourly points remain (at least 50), wait for the reset (an hour at most).</summary>
    internal static DateTimeOffset NextAfterSuccess(DateTimeOffset now, WorkTracksRate? rate)
    {
        var next = now + PollEvery;
        if (rate is { ResetAt: > 0 } r && r.Remaining < Math.Max(50, r.Limit / 10))
        {
            var reset = DateTimeOffset.FromUnixTimeMilliseconds(r.ResetAt);
            if (reset > next) next = reset < now + MaxBackoff ? reset : now + MaxBackoff;
        }
        return next;
    }

    internal static bool IsRateLimit(string? message) =>
        message is not null && (message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("RATE_LIMITED", StringComparison.Ordinal));

    /// <summary>
    /// What /api/work/tracks sends: nothing but enabled = false without a widget; otherwise the last snapshot, without
    /// the repositories in no section unless a widget shows "Other", and without the HANDOFF.md lines unless a widget shows
    /// them. Each widget groups the repositories into its own sections and cuts to its own window. Never calls GitHub.
    /// With <paramref name="widgetKey"/> ("pageId/widgetId", one this phone shows): that widget's own sections and errors
    /// as the agent reads them ("widget"), and only its errors as configErrors.
    /// </summary>
    public object ForPhone(AgentConfig cfg, string? deviceId = null, string? widgetKey = null)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (!WorkTracks.WidgetWanted(cfg)) return new { enabled = false, now, snapshot = (WorkTracksSnapshot?)null };
        var (_, listed, errors) = WorkTracks.Sections(cfg);
        object? widget = null;
        if (PanelWidgets.Find(cfg, deviceId, widgetKey, WorkTracks.WidgetType) is { } w)
        {
            var (sections, own) = WorkTracks.WidgetSections(cfg, w);
            // its task prefixes as the agent reads them: the phone filters the ids with these, one reader for both
            widget = new { sections, errors = own, taskPrefixes = WorkTracks.ParseTaskPrefixes(w.Opt("taskPrefixes")).Prefixes };
            errors = own;
        }
        if (_snap is not { } s) return new { enabled = true, now, snapshot = (WorkTracksSnapshot?)null, configErrors = errors, widget };
        var isListed = new HashSet<string>(listed, StringComparer.OrdinalIgnoreCase);
        var other = WorkTracks.OtherWanted(cfg);
        var handoff = WorkTracks.HandoffWanted(cfg);
        var shown = s.Repos.Where(r => other || isListed.Contains(r.Repo))
            .Select(r => handoff ? r : r with { Branches = r.Branches.Select(b => b with { Handoff = null }).ToList() }).ToList();
        return new { enabled = true, now, snapshot = s with { Repos = shown, ConfigErrors = errors }, configErrors = errors, widget };
    }

    private static async Task<GhAnswer> RunGh(IReadOnlyList<string> args, CancellationToken ct)
    {
        var gh = ToolProcess.Find("gh") ?? throw new InvalidOperationException("Install and sign in to the GitHub CLI (gh) on this computer");
        var (list, stdin) = GhCommand(args);
        var psi = new ProcessStartInfo(gh);
        foreach (var a in list) psi.ArgumentList.Add(a);
        var r = await ToolProcess.RunAsync(psi, TimeSpan.FromSeconds(30), ct, stdin);
        return new(r.ExitCode, r.Output, r.Error);
    }

    /// <summary>
    /// The gh command line with the query moved to standard input ("-F query=@-"): a details query of 150 branches is
    /// over 100,000 characters, past Windows' 32,767-character command line. The variables stay arguments.
    /// </summary>
    internal static (List<string> Args, string? Stdin) GhCommand(IReadOnlyList<string> args)
    {
        var list = new List<string>(args.Count);
        string? stdin = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (stdin is null && args[i] == "-f" && i + 1 < args.Count && args[i + 1].StartsWith("query=", StringComparison.Ordinal))
            {
                stdin = args[i + 1]["query=".Length..];
                list.Add("-F");
                list.Add("query=@-");
                i++;
                continue;
            }
            list.Add(args[i]);
        }
        return (list, stdin);
    }
}
