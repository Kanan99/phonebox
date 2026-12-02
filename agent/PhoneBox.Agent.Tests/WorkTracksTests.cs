using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public sealed class WorkTracksTests : IDisposable
{
    // what Results.Json uses for the endpoint
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-02T12:00:00Z");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-worktracks-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTime _time = new(Now);

    public WorkTracksTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ---------------------------------------------------------------- section lines

    [Fact]
    public void ASectionLineGivesItsNameAndRepositories()
    {
        var (section, error) = WorkTracks.ParseSectionLine(" BML: Kanan99/mujoco_net_tow, DevResearching/nav  Kanan99/gimbal-for-fun- ")!.Value;
        Assert.Null(error);
        Assert.Equal("BML", section!.Name);
        Assert.Equal(["Kanan99/mujoco_net_tow", "DevResearching/nav", "Kanan99/gimbal-for-fun-"], section.Repos);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("# PhD: later")]
    public void EmptyLinesAndCommentsAreSkipped(string line) => Assert.Null(WorkTracks.ParseSectionLine(line));

    [Theory]
    [InlineData("Kanan99/a, Kanan99/b")]
    [InlineData(": Kanan99/a")]
    public void ALineWithoutASectionNameIsReported(string line)
    {
        var (section, error) = WorkTracks.ParseSectionLine(line)!.Value;
        Assert.Null(section);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void BadRepositoriesAreReportedAndTheRestKept()
    {
        var (section, error) = WorkTracks.ParseSectionLine("PhD: Kanan99/PhD_Asiou, not-a-repo, a/b/c, -x/y")!.Value;
        Assert.Equal(["Kanan99/PhD_Asiou"], section!.Repos);
        Assert.Contains("not-a-repo", error);
        Assert.Contains("a/b/c", error);
        Assert.Contains("-x/y", error);
    }

    [Fact]
    public void AnEmptySectionIsKept()
    {
        var (section, error) = WorkTracks.ParseSectionLine("PhD:")!.Value;
        Assert.Null(error);
        Assert.Empty(section!.Repos);
    }

    [Fact]
    public void ARepositoryInTwoSectionsStaysInTheFirst()
    {
        var (store, _) = Start(["DFC: Kanan99/a, Kanan99/b", "BML: kanan99/A, Kanan99/c", "DFC: Kanan99/d"]);
        var (sections, listed, errors) = WorkTracks.Sections(store.Get());
        Assert.Equal(["Kanan99/a", "Kanan99/b", "Kanan99/c", "Kanan99/d"], listed);
        Assert.Equal(["Kanan99/c"], sections[1].Repos);
        Assert.Contains(errors, e => e.Contains("in DFC and BML"));
    }

    [Fact]
    public void ListedRepositoriesAreCapped()
    {
        var (store, _) = Start(["Big: " + string.Join(", ", Enumerable.Range(0, 33).Select(i => $"o/r{i}"))]);
        var (_, listed, errors) = WorkTracks.Sections(store.Get());
        Assert.Equal(WorkTracks.MaxListed, listed.Count);
        Assert.Equal(3, errors.Count);
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData(7, 7)]
    [InlineData(500, 90)]
    [InlineData(0, 1)]
    public void TheWindowIsClamped(int? days, int expected)
    {
        var (store, _) = Start(["S: o/r"], days: days);
        Assert.Equal(expected, WorkTracks.Days(store.Get()));
    }

    [Fact]
    public void AWidgetOnADisabledPageIsNotPolled()
    {
        var (store, monitor) = Start(["S: o/r"], pageEnabled: false);
        Assert.Empty(WorkTracks.Sections(store.Get()).Listed);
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

    // ---------------------------------------------------------------- discovery

    [Fact]
    public void DiscoveryAsksForTheViewersReposAndEveryListedOneByVariables()
    {
        var (query, vars) = WorkTracksQuery.BuildDiscovery(["DevResearching/nav"]);
        Assert.DoesNotContain("DevResearching", query);
        Assert.DoesNotContain("\"nav\"", query);
        Assert.Contains("viewer", query);
        Assert.Contains("ownerAffiliations:[OWNER, ORGANIZATION_MEMBER]", query);
        Assert.Contains("first:100", query);
        Assert.Equal(["o0=DevResearching", "n0=nav"], vars.Select(v => v.Key + "=" + v.Value));
        Assert.StartsWith("query {", WorkTracksQuery.BuildDiscovery([]).Query);
    }

    [Fact]
    public void DiscoveryMergesTheViewersReposWithTheListedOnes()
    {
        var found = WorkTracksQuery.ParseDiscovery(DiscoveryAnswer(), ["DevResearching/nav", "Kanan99/gone", "Kanan99/sim"]);
        Assert.Equal("Kanan99", found.Viewer);
        var byName = found.Repos.ToDictionary(r => r.Repo);
        Assert.Equal(["Kanan99/sim", "Kanan99/old", "Kanan99/archived", "DevResearching/nav", "Kanan99/gone"], found.Repos.Select(r => r.Repo));
        Assert.Equal("Could not resolve to a Repository with the name 'Kanan99/gone'.", byName["Kanan99/gone"].Error);
        Assert.Equal("develop", byName["DevResearching/nav"].Main);
        Assert.Equal(new WorkTracksRate(5000, 4990, 1, DateTimeOffset.Parse("2026-12-02T12:40:00Z").ToUnixTimeMilliseconds()), found.Rate);
    }

    [Fact]
    public void ChoosingKeepsActiveAndListedReposAndEveryRecentBranch()
    {
        var found = WorkTracksQuery.ParseDiscovery(DiscoveryAnswer(), ["DevResearching/nav", "Kanan99/gone"]);
        var picks = WorkTracksQuery.Choose(found.Repos, ["DevResearching/nav", "Kanan99/gone"], Now, 30);
        // old (pushed 40 days ago) and archived are not listed: left out; nav and gone are listed: kept
        Assert.Equal(["Kanan99/sim", "DevResearching/nav", "Kanan99/gone"], picks.Select(p => p.Repo.Repo));
        // GitHub listed them oldest first; the 45-day-old branch and main itself are left out
        Assert.Equal(["claude/new", "feat/RL-14", "fix/DEP-03"], picks[0].Branches);
        Assert.Empty(picks[1].Branches); // nav: listed, no recent branch
    }

    [Fact]
    public void AShorterWindowDropsOlderBranches()
    {
        var found = WorkTracksQuery.ParseDiscovery(DiscoveryAnswer(), []);
        var picks = WorkTracksQuery.Choose(found.Repos, [], Now, 1);
        Assert.Equal(["claude/new", "feat/RL-14"], picks.Single().Branches);
    }

    [Fact]
    public void BranchesAreCappedPerRepositoryAndInAll()
    {
        var many = Enumerable.Range(0, 25).Select(i => ($"b{i}", Now.AddHours(-i))).ToList();
        var repos = Enumerable.Range(0, 8).Select(i => new WorkTracksQuery.RepoInfo($"o/r{i}", "main", Now.AddHours(-i), false, many, false, null)).ToList();
        var picks = WorkTracksQuery.Choose(repos, [], Now, 30);
        Assert.Equal(WorkTracksQuery.MaxBranchesPerRepo, picks[0].Branches.Count);
        Assert.Equal(5, picks[0].Hidden);
        Assert.Equal(WorkTracksQuery.MaxBranches, picks.Sum(p => p.Branches.Count));
        // 7 repositories × 20 = 140: the last one gets the 10 left of the 150, the other 15 of its branches are hidden
        Assert.Equal((10, 15), (picks[7].Branches.Count, picks[7].Hidden));
    }

    [Fact]
    public void ACutBranchListIsFlagged()
    {
        var found = WorkTracksQuery.ParseDiscovery(DiscoveryAnswer(), []);
        Assert.True(found.Repos.Single(r => r.Repo == "Kanan99/sim").More); // totalCount 140 > 4 listed
    }

    // ---------------------------------------------------------------- details

    [Fact]
    public void DetailsAskOnlyForPickedBranchesByVariables()
    {
        var picks = Picks();
        var (query, vars) = WorkTracksQuery.BuildDetails(picks, new());
        Assert.DoesNotContain("feat/RL-14", query);
        Assert.DoesNotContain("Kanan99", query);
        Assert.Contains("d0: repository", query);
        Assert.DoesNotContain("d1: repository", query); // nav has no picked branch
        Assert.Contains(vars, v => v.Key == "r0_1" && v.Value == "refs/heads/feat/RL-14");
        Assert.Contains("compare(headRef:$m0)", query);
        Assert.Contains("file(path:\"HANDOFF.md\")", query);
        var (bare, bareVars) = WorkTracksQuery.BuildDetails(picks, new(Compare: false, Handoff: false));
        Assert.DoesNotContain("compare", bare);
        Assert.DoesNotContain("HANDOFF", bare);
        Assert.DoesNotContain(bareVars, v => v.Key == "m0");
    }

    [Fact]
    public void DetailsAreReadWithAheadBehindSwapped()
    {
        var (repos, rate) = WorkTracksQuery.ParseDetails(DetailsAnswer(), Picks());
        var sim = repos[0];
        Assert.Null(sim.Error);
        Assert.True(sim.More);
        // claude/new was deleted between the two requests: left out
        Assert.Equal(["feat/RL-14", "fix/DEP-03"], sim.Branches.Select(b => b.Name));
        var b = sim.Branches[0];
        Assert.Equal((3, 1), (b.Ahead!.Value, b.Behind!.Value)); // compare(): aheadBy 1 = default branch ahead = branch behind
        Assert.Equal(["RL-14", "X-02"], b.Tasks); // its own three commits; D-9 is a main commit further down
        Assert.Equal(["# HANDOFF", "Next: eval vs. SITL baseline"], b.Handoff);
        Assert.Null(sim.Branches[1].Handoff); // its "Could not resolve file" error is not a repository error
        Assert.Equal("DevResearching/nav", repos[1].Repo);
        Assert.Empty(repos[1].Branches);
        Assert.Equal(3, rate!.Cost);
    }

    [Fact]
    public void ARepositoryWhoseBranchesFailedSaysSo()
    {
        var json = Data(new JsonObject { ["d0"] = null }, new JsonArray(new JsonObject
        {
            ["path"] = new JsonArray("d0"),
            ["message"] = "Something went wrong while executing your query.",
        }));
        Assert.Equal("Something went wrong while executing your query.", WorkTracksQuery.ParseDetails(json, Picks()).Repos[0].Error);
    }

    [Fact]
    public void WithoutDetailsEveryPickStillShows()
    {
        var (repos, rate) = WorkTracksQuery.ParseDetails(null, Picks());
        Assert.Equal(2, repos.Count);
        Assert.All(repos, r => Assert.Empty(r.Branches));
        Assert.Null(rate);
    }

    [Fact]
    public void AnAnswerWithoutDataThrowsGitHubsMessage()
    {
        var json = """{"errors":[{"message":"Field 'file' doesn't exist on type 'Commit'"}]}""";
        var ex = Assert.Throws<InvalidOperationException>(() => WorkTracksQuery.ParseDetails(json, Picks()));
        Assert.Equal("file", WorkTracksQuery.MissingField(ex.Message));
    }

    [Theory]
    [InlineData("Field 'file' doesn't exist on type 'Commit'", "file")]
    [InlineData("Field 'compare' doesn't exist on type 'Ref'", "compare")]
    [InlineData("Field 'history' doesn't exist on type 'Commit'", null)]
    [InlineData("Could not resolve to a Repository", null)]
    public void MissingFieldsAreRecognised(string message, string? field) => Assert.Equal(field, WorkTracksQuery.MissingField(message));

    // ---------------------------------------------------------------- the monitor

    [Fact]
    public async Task APollDiscoversThenAsksForDetails()
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["BML: DevResearching/nav", "DFC: Kanan99/gone"], gh: Gh(queries));
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(2, queries.Count);
        Assert.Contains("viewer", queries[0]);
        Assert.Contains("d0: repository", queries[1]);
        var snap = monitor.Raw!;
        Assert.Null(snap.Error);
        Assert.Equal(("Kanan99", 30), (snap.Viewer, snap.Days));
        Assert.Equal(["Kanan99/sim", "DevResearching/nav", "Kanan99/gone"], snap.Repos.Select(r => r.Repo));
        Assert.Equal("Could not resolve to a Repository with the name 'Kanan99/gone'.", snap.Repos[2].Error);
        Assert.Equal(Now + WorkTracksMonitor.PollEvery, monitor.NextPoll);
    }

    [Fact]
    public async Task NothingRecentMeansOneRequest()
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["S: DevResearching/nav"], days: 1, gh: (args, _) =>
        {
            queries.Add(args[3]);
            return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, DiscoveryAnswer(onlyNav: true), ""));
        });
        await monitor.PollAsync(CancellationToken.None);
        Assert.Single(queries);
        Assert.Equal("DevResearching/nav", Assert.Single(monitor.Raw!.Repos).Repo);
    }

    [Fact]
    public async Task AFieldGitHubLacksIsDroppedAndTheDetailsAskedAgain()
    {
        var queries = new List<string>();
        var details = 0;
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: (args, _) =>
        {
            queries.Add(args[3]);
            if (args[3].Contains("viewer")) return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, DiscoveryAnswer(), ""));
            return Task.FromResult(++details == 1
                ? new WorkTracksMonitor.GhAnswer(1, """{"errors":[{"message":"Field 'file' doesn't exist on type 'Commit'"}]}""", "")
                : new WorkTracksMonitor.GhAnswer(0, DetailsAnswer(), ""));
        });
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(3, queries.Count);
        Assert.DoesNotContain("HANDOFF", queries[2]);
        Assert.Contains(monitor.Raw!.Notes, n => n.Contains("HANDOFF.md"));
        Assert.Null(monitor.Raw.Error);
    }

    [Fact]
    public async Task FailuresKeepTheLastListAndBackOff()
    {
        var fail = false;
        var queries = new List<string>();
        var ok = Gh(queries);
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: (args, ct) => fail
            ? Task.FromResult(new WorkTracksMonitor.GhAnswer(1, "", "error connecting to api.github.com\nmore"))
            : ok(args, ct));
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
        var (_, monitor) = Start(["S: o/r"], gh: (_, _) => throw new InvalidOperationException("Install and sign in to the GitHub CLI (gh) on this computer"));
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
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: Gh([]));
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
        var (store, monitor) = Start(["S: o/r"], widget: false);
        var json = JsonSerializer.SerializeToNode(monitor.ForPhone(store.Get()), Web)!.AsObject();
        Assert.False((bool)json["enabled"]!);
        Assert.Null(json["snapshot"]);
    }

    [Fact]
    public async Task HandoffLinesGoOutOnlyWhileAWidgetShowsThem()
    {
        var (store, monitor) = Start(["S: DevResearching/nav"], handoff: false, gh: Gh([]));
        await monitor.PollAsync(CancellationToken.None);
        var text = JsonSerializer.Serialize(monitor.ForPhone(store.Get()), Web);
        Assert.Contains("feat/RL-14", text);
        Assert.DoesNotContain("eval vs. SITL", text);
    }

    [Fact]
    public async Task WithOtherOffOnlyListedRepositoriesGoOut()
    {
        var (store, monitor) = Start(["S: DevResearching/nav"], other: false, gh: Gh([]));
        await monitor.PollAsync(CancellationToken.None);
        var repos = JsonSerializer.SerializeToNode(monitor.ForPhone(store.Get()), Web)!["snapshot"]!["repos"]!.AsArray();
        Assert.Equal("DevResearching/nav", (string)Assert.Single(repos)!["repo"]!);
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
        Assert.Equal("lines", options["sections"]);
        Assert.Equal("number", options["days"]);
        Assert.Equal("number", options["dimHours"]);
        Assert.Equal("bool", options["other"]);
        Assert.Equal("bool", options["handoff"]);
    }

    // ---------------------------------------------------------------- fixtures

    private (ConfigStore Store, WorkTracksMonitor Monitor) Start(string[] sections, bool widget = true, bool pageEnabled = true,
        bool handoff = true, bool other = true, int? days = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<WorkTracksMonitor.GhAnswer>>? gh = null)
    {
        var options = new Dictionary<string, object> { ["sections"] = sections, ["handoff"] = handoff, ["other"] = other };
        if (days is { } d) options["days"] = d;
        var json = JsonSerializer.Serialize(new
        {
            // the agent keeps one page on, so the widget's page is the second one
            pages = new[]
            {
                new { id = "home", title = "Home", enabled = true, widgets = Array.Empty<object>() },
                new { id = "p", title = "P", enabled = pageEnabled, widgets = widget
                    ? new object[] { new { id = "t", type = "worktracks", x = 0, y = 0, w = 6, h = 6, options } } : [] },
            },
        });
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        var store = new ConfigStore(path);
        gh ??= (_, _) => throw new InvalidOperationException("no gh in this test");
        return (store, new WorkTracksMonitor(store, NullLogger<WorkTracksMonitor>.Instance, gh, _time));
    }

    /// <summary>gh answering the discovery request with <see cref="DiscoveryAnswer"/> and the details one with <see cref="DetailsAnswer"/>.</summary>
    private static Func<IReadOnlyList<string>, CancellationToken, Task<WorkTracksMonitor.GhAnswer>> Gh(List<string> queries) => (args, _) =>
    {
        queries.Add(args[3]);
        var discovery = args[3].Contains("viewer");
        return Task.FromResult(new WorkTracksMonitor.GhAnswer(1, discovery ? DiscoveryAnswer() : DetailsAnswer(), ""));
    };

    private static string Data(JsonObject data, JsonArray? errors = null)
    {
        var root = new JsonObject { ["data"] = data };
        if (errors is not null) root["errors"] = errors;
        return root.ToJsonString();
    }

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:ssZ");

    private static JsonObject Repo(string name, DateTimeOffset pushed, string main = "main", (string Name, DateTimeOffset At)[]? branches = null,
        int? total = null, bool archived = false) => new()
        {
            ["nameWithOwner"] = name,
            ["pushedAt"] = Iso(pushed),
            ["isArchived"] = archived,
            ["defaultBranchRef"] = new JsonObject { ["name"] = main },
            ["refs"] = new JsonObject
            {
                ["totalCount"] = total ?? (branches?.Length ?? 0),
                ["nodes"] = new JsonArray((branches ?? []).Select(b => (JsonNode)new JsonObject
                {
                    ["name"] = b.Name,
                    ["target"] = new JsonObject { ["committedDate"] = Iso(b.At) },
                }).ToArray()),
            },
        };

    /// <summary>
    /// The viewer's repositories: sim (main, branches 45 days / 5 days / 3 hours / 20 minutes old, listed oldest first, 140 in
    /// all), old (pushed 40 days ago), archived; the listed nav (default branch "develop", nothing recent) and gone (not found).
    /// </summary>
    private static string DiscoveryAnswer(bool onlyNav = false)
    {
        var sim = Repo("Kanan99/sim", Now.AddMinutes(-20), branches:
        [
            ("feat/ancient", Now.AddDays(-45)), ("main", Now.AddHours(-1)), ("fix/DEP-03", Now.AddDays(-5)),
            ("feat/RL-14", Now.AddHours(-3)), ("claude/new", Now.AddMinutes(-20)),
        ], total: 140);
        var data = new JsonObject
        {
            ["rateLimit"] = new JsonObject { ["limit"] = 5000, ["cost"] = 1, ["remaining"] = 4990, ["resetAt"] = "2026-12-02T12:40:00Z" },
            ["viewer"] = new JsonObject
            {
                ["login"] = "Kanan99",
                ["repositories"] = new JsonObject { ["nodes"] = onlyNav ? new JsonArray() : new JsonArray(sim,
                    Repo("Kanan99/old", Now.AddDays(-40), branches: [("main", Now.AddDays(-40))]),
                    Repo("Kanan99/archived", Now.AddDays(-2), archived: true)) },
            },
            ["l0"] = Repo("DevResearching/nav", Now.AddDays(-50), main: "develop", branches: [("develop", Now.AddDays(-50))]),
        };
        var errors = new JsonArray();
        if (!onlyNav)
        {
            data["l1"] = null;
            errors.Add(new JsonObject
            {
                ["type"] = "NOT_FOUND",
                ["path"] = new JsonArray("l1"),
                ["message"] = "Could not resolve to a Repository with the name 'Kanan99/gone'.",
            });
        }
        return Data(data, errors);
    }

    private static List<WorkTracksQuery.Pick> Picks()
    {
        var found = WorkTracksQuery.ParseDiscovery(DiscoveryAnswer(), ["DevResearching/nav"]);
        return WorkTracksQuery.Choose(found.Repos, ["DevResearching/nav"], Now, 30);
    }

    private static JsonObject Detail(DateTimeOffset at, string subject, int? aheadBy = null, int? behindBy = null, string[]? history = null,
        string? handoff = null) => new()
        {
            ["compare"] = aheadBy is null ? null : new JsonObject { ["aheadBy"] = aheadBy, ["behindBy"] = behindBy },
            ["target"] = new JsonObject
            {
                ["committedDate"] = Iso(at),
                ["messageHeadline"] = subject,
                ["history"] = new JsonObject { ["nodes"] = new JsonArray((history ?? [subject]).Select(s => (JsonNode)new JsonObject { ["messageHeadline"] = s }).ToArray()) },
                ["handoff"] = handoff is null ? null : new JsonObject { ["object"] = new JsonObject { ["text"] = handoff, ["isBinary"] = false } },
            },
        };

    /// <summary>The details of sim's picked branches: claude/new deleted meanwhile (null), feat/RL-14, fix/DEP-03 without HANDOFF.md.</summary>
    private static string DetailsAnswer() => Data(new JsonObject
    {
        ["rateLimit"] = new JsonObject { ["limit"] = 5000, ["cost"] = 3, ["remaining"] = 4987, ["resetAt"] = "2026-12-02T12:40:00Z" },
        ["d0"] = new JsonObject
        {
            ["b0"] = null,
            ["b1"] = Detail(Now.AddHours(-3), "RL-14: curriculum stages", aheadBy: 1, behindBy: 3,
                history: ["RL-14: curriculum stages", "X-02 bump obs schema", "wip", "D-9 on main"], handoff: "# HANDOFF\n\nNext: eval vs. SITL baseline\n"),
            ["b2"] = Detail(Now.AddDays(-5), "DEP-03 retry param fetch", aheadBy: 6, behindBy: 2),
        },
    }, new JsonArray(new JsonObject
    {
        ["type"] = "NOT_FOUND",
        ["path"] = new JsonArray("d0", "b2", "target", "handoff"),
        ["message"] = "Could not resolve file for path 'HANDOFF.md'.",
    }));

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
