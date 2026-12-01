using System.Diagnostics;

namespace PhoneBox.Agent;

/// <summary>
/// Branches pushed in the last 7 days in the repositories the Work tracks widgets list, through the GitHub CLI (gh) the
/// way <see cref="GitHubMonitor"/> reads pull requests: one GraphQL request every 3 minutes, only while an enabled page
/// has such a widget. GitHub's rate limit is read from each answer: below a tenth of it the next poll waits for the reset;
/// failures back off from 3 minutes to an hour. The phone reads the last snapshot through /api/work/tracks.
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

    private volatile WorkTracksSnapshot? _snap;
    private WorkTracksQuery.Features _features = new();
    private readonly List<string> _featureNotes = [];
    private DateTimeOffset _nextPoll = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPoll = DateTimeOffset.MinValue;
    private string _polledKey = "";
    private int _failures;

    public WorkTracksMonitor(ConfigStore config, ILogger<WorkTracksMonitor> log) : this(config, log, RunGh, TimeProvider.System) { }

    internal WorkTracksMonitor(ConfigStore config, ILogger<WorkTracksMonitor> log,
        Func<IReadOnlyList<string>, CancellationToken, Task<GhAnswer>> gh, TimeProvider time)
    {
        _config = config;
        _log = log;
        _gh = gh;
        _time = time;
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
            try { if (Due(woke)) await PollAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogDebug("work tracks: {Msg}", ex.Message); }
            await Wake.Delay(CheckEvery, ct, wake);
        }
    }

    /// <summary>A poll is due on its schedule, after a refresh, or when the widgets' repository list changed.</summary>
    internal bool Due(bool woke)
    {
        var cfg = _config.Get();
        if (!WorkTracks.WidgetWanted(cfg)) return false;
        var now = _time.GetUtcNow();
        if (now >= _nextPoll) return true;
        if (now - _lastPoll < MinGap) return false;
        return woke || Key(WorkTracks.Repos(cfg).Repos) != _polledKey;
    }

    private static string Key(IEnumerable<WorkTracksRepo> repos) => string.Join("\n", repos.Select(r => r.FullName + "|" + r.Main));

    /// <summary>One poll: GitHub is asked once (again without a field GitHub's schema turns out not to have).</summary>
    internal async Task PollAsync(CancellationToken ct)
    {
        var (repos, configErrors) = WorkTracks.Repos(_config.Get());
        var now = _time.GetUtcNow();
        _lastPoll = now;
        _polledKey = Key(repos);
        if (repos.Count == 0)
        {
            _snap = new([], configErrors, [], now.ToUnixTimeMilliseconds(), null, null);
            _nextPoll = now + PollEvery;
            return;
        }
        string? failure = null;
        var rateLimited = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (query, vars) = WorkTracksQuery.Build(repos, _features);
            var args = new List<string> { "api", "graphql", "-f", "query=" + query };
            foreach (var v in vars) { args.Add("-f"); args.Add(v.Key + "=" + v.Value); } // -f: always a string, never @file
            GhAnswer answer;
            try { answer = await _gh(args, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { failure = ex.Message; break; }
            // gh exits 1 when the answer has "errors", but the body still has the data of the repositories that worked
            var body = answer.Output.TrimStart();
            if (!body.StartsWith('{'))
            {
                failure = "gh: " + (answer.Error.Trim().Split('\n')[0] is { Length: > 0 } e ? e : "exit code " + answer.ExitCode);
                rateLimited = IsRateLimit(answer.Error);
                break;
            }
            try
            {
                var result = WorkTracksQuery.Parse(body, repos, now);
                _failures = 0;
                _snap = new(result.Repos, configErrors, [.. _featureNotes], now.ToUnixTimeMilliseconds(), null, result.Rate);
                _nextPoll = NextAfterSuccess(now, result.Rate);
                return;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
            {
                switch (WorkTracksQuery.MissingField(ex.Message))
                {
                    case "file" when _features.Handoff:
                        _features = _features with { Handoff = false };
                        _featureNotes.Add("HANDOFF.md lines are off: GitHub's API has no Commit.file here");
                        continue;
                    case "compare" when _features.Compare:
                        _features = _features with { Compare = false };
                        _featureNotes.Add("Ahead / behind is off: GitHub's API has no Ref.compare here");
                        continue;
                }
                failure = ex.Message;
                rateLimited = IsRateLimit(ex.Message);
                break;
            }
        }
        _failures++;
        var wait = TimeSpan.FromMinutes(Math.Min(MaxBackoff.TotalMinutes, PollEvery.TotalMinutes * Math.Pow(2, _failures - 1)));
        if (rateLimited && _snap?.Rate is { ResetAt: > 0 } r)
        {
            var reset = DateTimeOffset.FromUnixTimeMilliseconds(r.ResetAt) - now;
            if (reset > wait) wait = reset < MaxBackoff ? reset : MaxBackoff;
        }
        _nextPoll = now + wait;
        _log.LogDebug("work tracks: {Msg}; next poll in {Wait}", failure, wait);
        var kept = _snap ?? new([], [], [], null, null, null);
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
    /// What /api/work/tracks sends: nothing but enabled = false without a widget; otherwise the last snapshot cut to the
    /// repositories the widgets list now (labels and project numbers as they are now), and without the HANDOFF.md lines
    /// unless a widget shows them. Never calls GitHub.
    /// </summary>
    public object ForPhone(AgentConfig cfg)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (!WorkTracks.WidgetWanted(cfg)) return new { enabled = false, now, snapshot = (WorkTracksSnapshot?)null };
        var (repos, errors) = WorkTracks.Repos(cfg);
        if (_snap is not { } s) return new { enabled = true, now, snapshot = (WorkTracksSnapshot?)null, configErrors = errors };
        var current = repos.ToDictionary(r => r.FullName, StringComparer.OrdinalIgnoreCase);
        var handoff = WorkTracks.HandoffWanted(cfg);
        var shown = s.Repos.Where(r => current.ContainsKey(r.Repo)).Select(r =>
        {
            var c = current[r.Repo];
            return r with
            {
                Label = c.Label,
                Project = c.Project,
                Branches = handoff ? r.Branches : r.Branches.Select(b => b with { Handoff = null }).ToList(),
            };
        }).OrderBy(r => r.Project ?? int.MaxValue).ThenBy(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList();
        return new { enabled = true, now, snapshot = s with { Repos = shown, ConfigErrors = errors }, configErrors = errors };
    }

    private static async Task<GhAnswer> RunGh(IReadOnlyList<string> args, CancellationToken ct)
    {
        var gh = ToolProcess.Find("gh") ?? throw new InvalidOperationException("Install and sign in to the GitHub CLI (gh) on this computer");
        var psi = new ProcessStartInfo(gh);
        foreach (var a in args) psi.ArgumentList.Add(a);
        var r = await ToolProcess.RunAsync(psi, TimeSpan.FromSeconds(30), ct);
        return new(r.ExitCode, r.Output, r.Error);
    }
}
