using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public sealed class WorkTracksTests : IDisposable
{
    // what Results.Json uses for the endpoint
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T12:00:00Z");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-worktracks-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTime _time = new(Now);

    public WorkTracksTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ---------------------------------------------------------------- repository lines

    [Fact]
    public void AFullLineGivesEveryField()
    {
        var line = WorkTracks.ParseRepoLine("  Kanan99/sim-rl | develop | Sim + RL | 1 ")!;
        Assert.Null(line.Error);
        Assert.Equal(new WorkTracksRepo("Kanan99", "sim-rl", "develop", "Sim + RL", 1), line.Repo);
    }

    [Fact]
    public void OnlyTheRepositoryIsRequired()
    {
        var repo = WorkTracks.ParseRepoLine("Kanan99/gimbal.sim")!.Repo!;
        Assert.Equal(("main", "gimbal.sim", (int?)null), (repo.Main, repo.Label, repo.Project));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("# a comment")]
    public void EmptyLinesAndCommentsAreSkipped(string line) => Assert.Null(WorkTracks.ParseRepoLine(line));

    [Theory]
    [InlineData("sim-rl")]
    [InlineData("a/b/c")]
    [InlineData("-bad/repo")]
    [InlineData("owner/..")]
    [InlineData("owner/re po")]
    [InlineData("owner/repo | ma:in")]
    [InlineData("owner/repo | main..x")]
    [InlineData("owner/repo | -main")]
    [InlineData("owner/repo | main | x | one")]
    [InlineData("owner/repo | main | x | 1000")]
    [InlineData("owner/repo | main | x | 1 | extra")]
    public void ABadLineIsReportedNotDropped(string text)
    {
        var line = WorkTracks.ParseRepoLine(text)!;
        Assert.Null(line.Repo);
        Assert.False(string.IsNullOrEmpty(line.Error));
    }

    [Fact]
    public void ReposAreJoinedAcrossWidgetsOnceEachAndCapped()
    {
        var lines = Enumerable.Range(0, 12).Select(i => $"o/r{i}").Prepend("O/R0 | dev").Append("not a repo").ToArray();
        var (store, _) = Start(lines);
        var (repos, errors) = WorkTracks.Repos(store.Get());
        Assert.Equal(WorkTracks.MaxRepos, repos.Count);
        Assert.Equal("dev", repos[0].Main); // the first mention wins, case-insensitively
        Assert.Contains(errors, e => e.StartsWith("not a repo:"));
        Assert.Contains(errors, e => e.StartsWith("o/r10:") && e.Contains("first 10"));
    }

    [Fact]
    public void AWidgetOnADisabledPageIsNotPolled()
    {
        var (store, monitor) = Start(["o/r"], pageEnabled: false);
        Assert.Empty(WorkTracks.Repos(store.Get()).Repos);
        Assert.False(monitor.Due(woke: true));
    }

    // ---------------------------------------------------------------- task ids and HANDOFF.md

    [Theory]
    [InlineData("feat/RL-12_reward", "RL-12")]
    [InlineData("fix DEP-3, D-4 and X-10 (RL-7)", "DEP-3,D-4,X-10,RL-7")]
    [InlineData("XD-1 MD-5 RLX-2", "")]
    [InlineData("RL-123456 rl-12 D-", "")]
    [InlineData("X-01 then X-01 again", "X-01")]
    public void TaskIdsAreFoundOnlyAsWholeIds(string text, string expected) =>
        Assert.Equal(expected, string.Join(",", WorkTracks.TaskIds(text)));

    [Fact]
    public void HandoffKeepsTheFirstEightNonEmptyLinesCut()
    {
        var text = "# Handoff\r\n\r\n" + string.Join("\n", Enumerable.Range(1, 12).Select(i => $"line {i}")) + "\n" + new string('x', 300);
        var head = WorkTracks.HandoffHead(text)!;
        Assert.Equal(8, head.Count);
        Assert.Equal("# Handoff", head[0]);
        Assert.Equal("line 7", head[7]);
        Assert.Null(WorkTracks.HandoffHead(null));
        Assert.Equal(WorkTracks.HandoffLineChars, WorkTracks.HandoffHead(new string('y', 500))![0].Length);
    }

    // ---------------------------------------------------------------- the query

    [Fact]
    public void NamesTravelAsVariablesNeverInTheQueryText()
    {
        var repos = new[] { new WorkTracksRepo("Kanan99", "secret-name", "release/v2", "L", null) };
        var (query, vars) = WorkTracksQuery.Build(repos, new());
        Assert.DoesNotContain("Kanan99", query);
        Assert.DoesNotContain("secret-name", query);
        Assert.DoesNotContain("release/v2", query);
        Assert.Equal(["o0=Kanan99", "n0=secret-name", "m0=release/v2"], vars.Select(v => v.Key + "=" + v.Value));
        Assert.Contains("rateLimit", query);
        Assert.Contains("compare(headRef:$m0)", query);
        Assert.Contains("file(path:\"HANDOFF.md\")", query);
    }

    [Fact]
    public void FieldsGitHubLacksAreLeftOut()
    {
        var (query, vars) = WorkTracksQuery.Build([new("o", "r", "main", "r", null)], new(Compare: false, Handoff: false));
        Assert.DoesNotContain("compare", query);
        Assert.DoesNotContain("HANDOFF", query);
        Assert.DoesNotContain(vars, v => v.Key == "m0");
    }

    [Theory]
    [InlineData("Field 'file' doesn't exist on type 'Commit'", "file")]
    [InlineData("Field 'compare' doesn't exist on type 'Ref'", "compare")]
    [InlineData("Field 'history' doesn't exist on type 'Commit'", null)]
    [InlineData("Could not resolve to a Repository", null)]
    public void MissingFieldsAreRecognised(string message, string? field) => Assert.Equal(field, WorkTracksQuery.MissingField(message));

    // ---------------------------------------------------------------- reading the answer

    private static readonly WorkTracksRepo SimRl = new("Kanan99", "sim-rl", "main", "Sim", 1);
    private static readonly WorkTracksRepo Gone = new("Kanan99", "gone", "main", "Gone", 2);

    [Fact]
    public void BranchesAreReadWithAheadBehindSwappedAndTheWindowApplied()
    {
        var result = WorkTracksQuery.Parse(Answer(), [SimRl, Gone], Now);
        var repo = result.Repos[0];
        Assert.Null(repo.Error);
        Assert.False(repo.More);
        // main itself and the 9-day-old branch are left out; newest first
        Assert.Equal(["feat/RL-12-reward", "claude/old-ish"], repo.Branches.Select(b => b.Name));
        var b = repo.Branches[0];
        Assert.Equal((2, 5), (b.Ahead!.Value, b.Behind!.Value)); // compare(): aheadBy 5 = main ahead = branch behind
        Assert.Equal("RL-12: shaped reward", b.Subject);
        // the branch name and its own two commits; X-99 is in a main commit further down the history
        Assert.Equal(["RL-12", "D-3"], b.Tasks);
        Assert.Equal(["# Handoff", "Status: reward shaping done"], b.Handoff);
        Assert.False(b.Stale);
        Assert.True(repo.Branches[1].Stale);
        Assert.Null(repo.Branches[1].Handoff); // no HANDOFF.md
        Assert.Null(repo.Branches[1].Ahead);   // GitHub could not compare
        Assert.Equal(["X-5"], repo.Branches[1].Tasks); // unknown comparison: the tip's subject only
    }

    [Fact]
    public void ARepositoryGitHubCouldNotReturnGetsItsOwnError()
    {
        var result = WorkTracksQuery.Parse(Answer(), [SimRl, Gone], Now);
        Assert.Equal("Could not resolve to a Repository with the name 'Kanan99/gone'.", result.Repos[1].Error);
        Assert.Empty(result.Repos[1].Branches);
        Assert.Equal(new WorkTracksRate(5000, 4990, 2, DateTimeOffset.Parse("2026-12-01T12:40:00Z").ToUnixTimeMilliseconds()), result.Rate);
    }

    [Fact]
    public void ABranchWithoutHandoffIsNotAnError()
    {
        // what GitHub really answers for a branch with no HANDOFF.md (seen on Kanan99/phonebox): a null field plus an error
        var json = Data(new JsonObject
        {
            ["r0"] = new JsonObject { ["refs"] = new JsonObject { ["totalCount"] = 1, ["nodes"] = new JsonArray(Ref("feat/x", Now.AddHours(-1))) } },
        }, new JsonArray(new JsonObject
        {
            ["type"] = "NOT_FOUND",
            ["path"] = new JsonArray("r0", "refs", "nodes", 0, "target", "handoff"),
            ["message"] = "Could not resolve file for path 'HANDOFF.md'.",
        }));
        var repo = WorkTracksQuery.Parse(json, [SimRl], Now).Repos[0];
        Assert.Null(repo.Error);
        Assert.Equal("feat/x", Assert.Single(repo.Branches).Name);
        Assert.Null(repo.Branches[0].Handoff);
    }

    [Fact]
    public void AnErrorInsideARepositoryOtherThanHandoffIsStillShown()
    {
        var json = Data(new JsonObject { ["r0"] = new JsonObject { ["refs"] = null } }, new JsonArray(new JsonObject
        {
            ["path"] = new JsonArray("r0", "refs"),
            ["message"] = "Something went wrong while executing your query.",
        }));
        Assert.Equal("Something went wrong while executing your query.", WorkTracksQuery.Parse(json, [SimRl], Now).Repos[0].Error);
    }

    [Theory]
    [InlineData(2, true)]   // the cut list's last branch is 2 days old: more may be hidden
    [InlineData(20, false)] // the last one is out of the window anyway
    public void ACutListSaysSoOnlyWhenBranchesMayBeHidden(int lastDaysAgo, bool more)
    {
        var nodes = new JsonArray(Ref("a", Now.AddHours(-1)), Ref("b", Now.AddDays(-lastDaysAgo)));
        var json = Data(new JsonObject { ["r0"] = new JsonObject { ["refs"] = new JsonObject { ["totalCount"] = 80, ["nodes"] = nodes } } });
        Assert.Equal(more, WorkTracksQuery.Parse(json, [SimRl], Now).Repos[0].More);
    }

    [Fact]
    public void AnUnsortedCutListAlsoSaysMore()
    {
        var nodes = new JsonArray(Ref("a", Now.AddDays(-20)), Ref("b", Now.AddHours(-1)));
        var json = Data(new JsonObject { ["r0"] = new JsonObject { ["refs"] = new JsonObject { ["totalCount"] = 80, ["nodes"] = nodes } } });
        Assert.True(WorkTracksQuery.Parse(json, [SimRl], Now).Repos[0].More);
    }

    [Fact]
    public void AnAnswerWithoutDataThrowsGitHubsMessage()
    {
        var json = """{"errors":[{"message":"Field 'file' doesn't exist on type 'Commit'"}]}""";
        var ex = Assert.Throws<InvalidOperationException>(() => WorkTracksQuery.Parse(json, [SimRl], Now));
        Assert.Equal("file", WorkTracksQuery.MissingField(ex.Message));
    }

    // ---------------------------------------------------------------- the monitor

    [Fact]
    public async Task AFieldGitHubLacksIsDroppedAndTheQueryRepeated()
    {
        var calls = new List<IReadOnlyList<string>>();
        var (_, monitor) = Start(["Kanan99/sim-rl"], gh: (args, _) =>
        {
            calls.Add(args);
            return Task.FromResult(calls.Count == 1
                ? new WorkTracksMonitor.GhAnswer(1, """{"errors":[{"message":"Field 'file' doesn't exist on type 'Commit'"}]}""", "")
                : new WorkTracksMonitor.GhAnswer(0, Answer(), ""));
        });
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(2, calls.Count);
        Assert.DoesNotContain("HANDOFF", calls[1][3]);
        var snap = monitor.Raw!;
        Assert.Null(snap.Error);
        Assert.Contains(snap.Notes, n => n.Contains("HANDOFF.md"));
        Assert.Equal(Now + WorkTracksMonitor.PollEvery, monitor.NextPoll);
        // every value is passed with -f (a string, never "@file")
        Assert.All(Enumerable.Range(0, calls[0].Count).Where(i => i >= 2 && i % 2 == 0), i => Assert.Equal("-f", calls[0][i]));
    }

    [Fact]
    public async Task FailuresKeepTheLastListAndBackOff()
    {
        var fail = false;
        var (_, monitor) = Start(["Kanan99/sim-rl"], gh: (_, _) => Task.FromResult(fail
            ? new WorkTracksMonitor.GhAnswer(1, "", "error connecting to api.github.com\nmore")
            : new WorkTracksMonitor.GhAnswer(0, Answer(), "")));
        await monitor.PollAsync(CancellationToken.None);
        fail = true;
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal("gh: error connecting to api.github.com", monitor.Raw!.Error);
        Assert.Equal(2, monitor.Raw.Repos[0].Branches.Count);
        Assert.Equal(Now + TimeSpan.FromMinutes(3), monitor.NextPoll);
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(Now + TimeSpan.FromMinutes(6), monitor.NextPoll);
    }

    [Fact]
    public async Task AMissingGhIsAnErrorNotACrash()
    {
        var (_, monitor) = Start(["Kanan99/sim-rl"], gh: (_, _) => throw new InvalidOperationException("Install and sign in to the GitHub CLI (gh) on this computer"));
        await monitor.PollAsync(CancellationToken.None);
        Assert.StartsWith("Install and sign in", monitor.Raw!.Error);
    }

    [Fact]
    public void ALowRateLimitWaitsForTheReset()
    {
        var reset = Now.AddMinutes(25);
        Assert.Equal(reset, WorkTracksMonitor.NextAfterSuccess(Now, new(5000, 400, 2, reset.ToUnixTimeMilliseconds())));
        Assert.Equal(Now.AddMinutes(3), WorkTracksMonitor.NextAfterSuccess(Now, new(5000, 600, 2, reset.ToUnixTimeMilliseconds())));
        Assert.Equal(Now.AddHours(1), WorkTracksMonitor.NextAfterSuccess(Now, new(5000, 10, 2, Now.AddHours(5).ToUnixTimeMilliseconds())));
    }

    [Theory]
    [InlineData("API rate limit exceeded for user", true)]
    [InlineData("You have exceeded a secondary rate limit", true)]
    [InlineData("type: RATE_LIMITED", true)]
    [InlineData("Bad credentials", false)]
    public void RateLimitErrorsAreRecognised(string message, bool limited) => Assert.Equal(limited, WorkTracksMonitor.IsRateLimit(message));

    [Fact]
    public async Task ARefreshWithinThirtySecondsDoesNotPollAgain()
    {
        var (_, monitor) = Start(["Kanan99/sim-rl"], gh: (_, _) => Task.FromResult(new WorkTracksMonitor.GhAnswer(0, Answer(), "")));
        Assert.True(monitor.Due(woke: false)); // never polled
        await monitor.PollAsync(CancellationToken.None);
        Assert.False(monitor.Due(woke: false));
        Assert.False(monitor.Due(woke: true));
        _time.Now = Now.AddSeconds(31);
        Assert.True(monitor.Due(woke: true));
        Assert.False(monitor.Due(woke: false));
    }

    // ---------------------------------------------------------------- what the phone gets

    [Fact]
    public void WithoutAWidgetThePhoneGetsOnlyEnabledFalse()
    {
        var (store, monitor) = Start(["o/r"], widget: false);
        var json = JsonSerializer.SerializeToNode(monitor.ForPhone(store.Get()), Web)!.AsObject();
        Assert.False((bool)json["enabled"]!);
        Assert.Null(json["snapshot"]);
    }

    [Fact]
    public async Task HandoffLinesGoOutOnlyWhileAWidgetShowsThem()
    {
        var (store, monitor) = Start(["Kanan99/sim-rl"], handoff: false, gh: (_, _) => Task.FromResult(new WorkTracksMonitor.GhAnswer(0, Answer(), "")));
        await monitor.PollAsync(CancellationToken.None);
        var text = JsonSerializer.Serialize(monitor.ForPhone(store.Get()), Web);
        Assert.Contains("feat/RL-12-reward", text);
        Assert.DoesNotContain("reward shaping done", text);
    }

    [Fact]
    public async Task ARepositoryTakenOffTheListLeavesThePhoneAtOnce()
    {
        var (_, monitor) = Start(["Kanan99/sim-rl", "Kanan99/gone"], gh: (_, _) => Task.FromResult(new WorkTracksMonitor.GhAnswer(1, Answer(), "")));
        await monitor.PollAsync(CancellationToken.None);
        var (store2, _) = Start(["Kanan99/gone | main | Renamed | 7"]);
        var snap = JsonSerializer.SerializeToNode(monitor.ForPhone(store2.Get()), Web)!["snapshot"]!;
        var repos = snap["repos"]!.AsArray();
        Assert.Single(repos);
        Assert.Equal("Renamed", (string)repos[0]!["label"]!);
        Assert.Equal(7, (int)repos[0]!["project"]!);
    }

    [Fact]
    public void ThePathIsServedToThePhoneOverWiFiAndUsb()
    {
        // no gate edit: /api/work/* is on the phone's list already; this fails if that ever narrows
        Assert.True(Lan.AllowedOverLan(WorkTracksEndpoints.TracksPath));
        Assert.True(UsbLink.Allowed("GET", WorkTracksEndpoints.TracksPath));
    }

    [Fact]
    public void TheCatalogEntryHasTheOptionsTheAgentReads()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "PhoneBox.Agent", "widgets.json");
        var catalog = JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        var entry = catalog.Single(w => (string?)w!["type"] == WorkTracks.WidgetType)!;
        var options = entry["options"]!.AsArray().ToDictionary(o => (string)o!["key"]!, o => (string)o!["type"]!);
        Assert.Equal("lines", options["repos"]);
        Assert.Equal("bool", options["handoff"]);
    }

    // ---------------------------------------------------------------- fixtures

    private (ConfigStore Store, WorkTracksMonitor Monitor) Start(string[] repos, bool widget = true, bool pageEnabled = true,
        bool handoff = true, Func<IReadOnlyList<string>, CancellationToken, Task<WorkTracksMonitor.GhAnswer>>? gh = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            // the agent keeps one page on, so the widget's page is the second one
            pages = new[]
            {
                new { id = "home", title = "Home", enabled = true, widgets = Array.Empty<object>() },
                new { id = "p", title = "P", enabled = pageEnabled, widgets = widget
                    ? new object[] { new { id = "t", type = "worktracks", x = 0, y = 0, w = 6, h = 6, options = new { repos, handoff } } } : [] },
            },
        });
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        var store = new ConfigStore(path);
        gh ??= (_, _) => throw new InvalidOperationException("no gh in this test");
        return (store, new WorkTracksMonitor(store, NullLogger<WorkTracksMonitor>.Instance, gh, _time));
    }

    private static JsonObject Ref(string name, DateTimeOffset at, string subject = "work", int? aheadBy = null, int? behindBy = null,
        string[]? history = null, string? handoff = null) => new()
        {
            ["name"] = name,
            ["compare"] = aheadBy is null ? null : new JsonObject { ["aheadBy"] = aheadBy, ["behindBy"] = behindBy },
            ["target"] = new JsonObject
            {
                ["committedDate"] = at.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                ["messageHeadline"] = subject,
                ["history"] = new JsonObject { ["nodes"] = new JsonArray((history ?? [subject]).Select(s => (JsonNode)new JsonObject { ["messageHeadline"] = s }).ToArray()) },
                ["handoff"] = handoff is null ? null : new JsonObject { ["object"] = new JsonObject { ["text"] = handoff, ["isBinary"] = false } },
            },
        };

    private static string Data(JsonObject data, JsonArray? errors = null)
    {
        var root = new JsonObject { ["data"] = data };
        if (errors is not null) root["errors"] = errors;
        return root.ToJsonString();
    }

    /// <summary>sim-rl: main, a fresh branch 2 ahead / 5 behind, a 30-hour-old one, a 9-day-old one; "gone" not found.</summary>
    private static string Answer() => Data(new JsonObject
    {
        ["rateLimit"] = new JsonObject { ["limit"] = 5000, ["cost"] = 2, ["remaining"] = 4990, ["resetAt"] = "2026-12-01T12:40:00Z" },
        ["r0"] = new JsonObject
        {
            ["refs"] = new JsonObject
            {
                ["totalCount"] = 4,
                ["nodes"] = new JsonArray(
                    Ref("main", Now.AddMinutes(-10), "merge X-1", 0, 0),
                    Ref("feat/RL-12-reward", Now.AddHours(-2), "RL-12: shaped reward", aheadBy: 5, behindBy: 2,
                        history: ["RL-12: shaped reward", "D-3 sensor stub", "X-99 shared interface on main"],
                        handoff: "# Handoff\n\nStatus: reward shaping done\n"),
                    Ref("claude/old-ish", Now.AddHours(-30), "X-5 wip", history: ["X-5 wip", "X-6 older"]),
                    Ref("feat/ancient", Now.AddDays(-9), "RL-1")),
            },
        },
        ["r1"] = null,
    }, new JsonArray(new JsonObject
    {
        ["type"] = "NOT_FOUND",
        ["path"] = new JsonArray("r1"),
        ["message"] = "Could not resolve to a Repository with the name 'Kanan99/gone'.",
    }));

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
