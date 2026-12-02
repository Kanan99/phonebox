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
        // old (pushed 40 days ago) and archived are not listed: left out; nav and gone are listed: kept, and read first
        Assert.Equal(["DevResearching/nav", "Kanan99/gone", "Kanan99/sim"], picks.Select(p => p.Repo.Repo));
        // GitHub listed them oldest first; the 45-day-old branch and main itself are left out
        Assert.Equal(["claude/new", "feat/RL-14", "fix/DEP-03"], picks[SimIndex(picks)].Branches);
        Assert.Empty(picks[0].Branches); // nav: listed, no recent branch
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
        var many = Enumerable.Range(0, 60).Select(i => ($"b{i}", Now.AddHours(-i))).ToList();
        var repos = Enumerable.Range(0, 4).Select(i => new WorkTracksQuery.RepoInfo($"o/r{i}", "main", Now.AddHours(-i), false, many, false, null)).ToList();
        var picks = WorkTracksQuery.Choose(repos, [], Now, 30);
        Assert.Equal(50, WorkTracksQuery.MaxBranchesPerRepo);
        Assert.Equal((50, 10), (picks[0].Branches.Count, picks[0].Hidden));
        Assert.Equal(WorkTracksQuery.MaxBranches, picks.Sum(p => p.Branches.Count));
        // 3 repositories × 50 = 150: nothing is left for the fourth, all 60 of its branches are hidden
        Assert.Equal((0, 60), (picks[3].Branches.Count, picks[3].Hidden));
    }

    [Fact]
    public void AnOlderBranchInABusyRepositoryIsStillFetched()
    {
        // 30 branches in the window: before WT-1 only the newest 20 were fetched, so an older blocked one was never read
        var branches = Enumerable.Range(0, 30).Select(i => ($"b{i}", Now.AddDays(-i * 0.9))).ToList();
        var pick = WorkTracksQuery.Choose([new("o/r", "main", Now, false, branches, false, null)], [], Now, 30).Single();
        Assert.Equal(30, pick.Branches.Count);
        Assert.Equal(0, pick.Hidden);
    }

    [Fact]
    public void ListedRepositoriesAreReadBeforeBusyUnlistedOnes()
    {
        var busy = Enumerable.Range(0, 60).Select(i => ($"b{i}", Now.AddHours(-i))).ToList();
        var repos = Enumerable.Range(0, 3).Select(i => new WorkTracksQuery.RepoInfo($"o/busy{i}", "main", Now.AddMinutes(-i), false, busy, false, null)).ToList();
        repos.Add(new("o/listed", "main", Now.AddDays(-2), false, [("feat/blocked", Now.AddDays(-2))], false, null));
        var picks = WorkTracksQuery.Choose(repos, ["o/listed"], Now, 30);
        Assert.Equal("o/listed", picks[0].Repo.Repo); // pushed last of all, but listed: read first
        Assert.Equal(["feat/blocked"], picks[0].Branches);
        Assert.Equal(WorkTracksQuery.MaxBranches, picks.Sum(p => p.Branches.Count));
        // with no widget showing Other, unlisted repositories are not read at all
        Assert.Equal(["o/listed"], WorkTracksQuery.Choose(repos, ["o/listed"], Now, 30, others: false).Select(p => p.Repo.Repo));
    }

    // ---------------------------------------------------------------- WT-1: the track status line

    [Fact]
    public void AFullStatusLineIsRead()
    {
        var s = WorkTracks.ParseTrackLine("<!-- track: state=blocked; waiting=Proceed on plan step 3; decisions=2; at=2026-12-02T13:40Z -->")!;
        Assert.Equal(new TrackStatus("blocked", "Proceed on plan step 3", 2, DateTimeOffset.Parse("2026-12-02T13:40:00Z").ToUnixTimeMilliseconds()), s);
    }

    [Theory]
    [InlineData("<!-- track: state=working -->", "working", null, null, false)]                                    // missing keys
    [InlineData("<!-- track: at=2026-12-02T13:40:05Z;decisions=0 ; state=review -->", "review", null, 0, true)]    // other order, spaces
    [InlineData("<!--track:state=done;owner=me;x-->", "done", null, null, false)]                                 // extra keys, no spaces
    [InlineData("<!-- track: state=Blocked; waiting= a; b -->", "blocked", "a", null, false)]                      // case; ';' ends a value
    [InlineData("  <!-- TRACK: state=paused; waiting=GPU queue -->  ", "paused", "GPU queue", null, false)]        // unknown state as written
    [InlineData("<!-- track: state=blocked; decisions=two; at=yesterday -->", "blocked", null, null, false)]       // unreadable values dropped
    [InlineData("\uFEFF<!-- track: state=working -->\r", "working", null, null, false)]                              // BOM and CRLF
    public void StatusLinesAreReadTolerantly(string line, string state, string? waiting, int? decisions, bool hasAt)
    {
        var s = WorkTracks.ParseTrackLine(line)!;
        Assert.Equal((state, waiting, decisions, hasAt), (s.State, s.Waiting, s.Decisions, s.At is not null));
    }

    [Theory]
    [InlineData("")]
    [InlineData("# Handoff")]
    [InlineData("<!-- track: waiting=no state -->")]
    [InlineData("<!-- track: state= -->")]
    [InlineData("<!-- track: state=blocked")]
    [InlineData("<!-- not a track line: state=blocked -->")]
    [InlineData("track: state=blocked")]
    public void AMalformedStatusLineIsIgnored(string line) => Assert.Null(WorkTracks.ParseTrackLine(line));

    [Theory]
    [InlineData("<!-- track: state=working --> <!-- note -->")]   // a second comment: the line is not a status line alone
    [InlineData("<!-- track: state=working --> trailing text")]
    public void TheStatusCommentMustBeAloneOnItsLine(string line) => Assert.Null(WorkTracks.ParseTrackLine(line));

    [Fact]
    public void InvisibleAndDirectionCharactersAreDropped()
    {
        var s = WorkTracks.ParseTrackLine("<!-- track: state=blocked; waiting=\u202Eevorppa\u200B now\u2028 -->")!;
        Assert.Equal("evorppa now", s.Waiting);
    }

    [Fact]
    public void LongValuesAreCutAndControlCharactersDropped()
    {
        var s = WorkTracks.ParseTrackLine($"<!-- track: state={new string('s', 40)}; waiting={new string('w', 300)}\u0007 -->")!;
        Assert.Equal(WorkTracks.StateChars, s.State.Length);
        Assert.Equal(WorkTracks.WaitingChars, s.Waiting!.Length);
        Assert.DoesNotContain('\u0007', s.Waiting);
    }

    [Fact]
    public void TheStatusLineIsTakenOutOfTheHandoffLines()
    {
        var text = "<!-- track: state=blocked; waiting=Proceed -->\r\n# HANDOFF\n" + string.Join("\n", Enumerable.Range(1, 9).Select(i => $"line {i}"));
        var (status, head) = WorkTracks.ReadHandoff(text);
        Assert.Equal("blocked", status!.State);
        Assert.Equal(8, head!.Count);
        Assert.Equal("# HANDOFF", head[0]); // the status line did not use up one of the 8
        Assert.Equal("line 7", head[7]);
    }

    [Fact]
    public void AStatusLineNotOnLineOneIsJustText()
    {
        var (status, head) = WorkTracks.ReadHandoff("# HANDOFF\n<!-- track: state=blocked -->\nmore");
        Assert.Null(status);
        Assert.Equal(["# HANDOFF", "<!-- track: state=blocked -->", "more"], head);
    }

    [Fact]
    public void AnUnreadableStatusLineIsLeftOutButIgnored()
    {
        var (status, head) = WorkTracks.ReadHandoff("<!-- track: waiting=forgot the state -->\nWhere it stands");
        Assert.Null(status);
        Assert.Equal(["Where it stands"], head);
        Assert.Equal((null, null), WorkTracks.ReadHandoff(null));
        Assert.Empty(WorkTracks.ReadHandoff("<!-- track: state=done -->").Head!);
    }

    [Theory]
    [InlineData("handoff: blocked on plan step 3 [skip ci]", true)]
    [InlineData("  Handoff: update", true)]
    [InlineData("Update HANDOFF.md", false)]
    [InlineData("RL-14: handoff: not at the start", false)]
    public void StatusCommitsAreRecognised(string subject, bool status) => Assert.Equal(status, WorkTracks.IsStatusCommit(subject));

    [Fact]
    public void StatusCommitsDoNotMakeABranchLookWorkedOn()
    {
        var json = Data(new JsonObject
        {
            ["d0"] = new JsonObject
            {
                ["b0"] = new JsonObject
                {
                    ["compare"] = new JsonObject { ["aheadBy"] = 0, ["behindBy"] = 4 },
                    ["target"] = new JsonObject
                    {
                        ["committedDate"] = Iso(Now.AddMinutes(-5)),
                        ["messageHeadline"] = "handoff: blocked [skip ci]",
                        ["history"] = new JsonObject { ["nodes"] = new JsonArray(
                            new JsonObject { ["messageHeadline"] = "handoff: blocked [skip ci]", ["committedDate"] = Iso(Now.AddMinutes(-5)) },
                            new JsonObject { ["messageHeadline"] = "handoff: working", ["committedDate"] = Iso(Now.AddDays(-1)) },
                            new JsonObject { ["messageHeadline"] = "RL-14: curriculum stages", ["committedDate"] = Iso(Now.AddDays(-3)) },
                            new JsonObject { ["messageHeadline"] = "X-02 bump schema", ["committedDate"] = Iso(Now.AddDays(-4)) }) },
                        ["handoff"] = new JsonObject { ["object"] = new JsonObject { ["text"] = "<!-- track: state=blocked; waiting=Proceed -->\n# HANDOFF\nplan ready", ["isBinary"] = false } },
                    },
                },
            },
        });
        var pick = new WorkTracksQuery.Pick(new("o/r", "main", Now, false, [], false, null), ["feat/RL-14"], 0);
        var b = WorkTracksQuery.ParseDetails(json, [pick]).Repos[0].Branches.Single();
        Assert.Equal("RL-14: curriculum stages", b.Subject);
        Assert.Equal(Now.AddDays(-3).ToUnixTimeMilliseconds(), b.WorkAt);
        Assert.Equal(Now.AddMinutes(-5).ToUnixTimeMilliseconds(), b.LastCommitAt); // still in the window by its last commit
        Assert.Equal(["RL-14", "X-02"], b.Tasks);
        Assert.Equal(("blocked", "Proceed"), (b.Status!.State, b.Status.Waiting));
        Assert.Equal(["# HANDOFF", "plan ready"], b.Handoff);
    }

    [Fact]
    public void WhenEveryFetchedCommitIsAStatusCommitTheOldestIsTheLastWork()
    {
        var nodes = new JsonArray(Enumerable.Range(0, 3).Select(i => (JsonNode)new JsonObject
        {
            ["messageHeadline"] = $"handoff: blocked {i}",
            ["committedDate"] = Iso(Now.AddDays(-i)),
        }).ToArray());
        var json = Data(new JsonObject { ["d0"] = new JsonObject { ["b0"] = new JsonObject
        {
            ["target"] = new JsonObject { ["committedDate"] = Iso(Now), ["messageHeadline"] = "handoff: blocked 0", ["history"] = new JsonObject { ["nodes"] = nodes } },
        } } });
        var pick = new WorkTracksQuery.Pick(new("o/r", "main", Now, false, [], false, null), ["feat/x"], 0);
        var b = WorkTracksQuery.ParseDetails(json, [pick]).Repos[0].Branches.Single();
        Assert.Equal(Now.AddDays(-2).ToUnixTimeMilliseconds(), b.WorkAt);
    }

    // ---------------------------------------------------------------- WT-2: the session link

    [Theory]
    [InlineData("Fix it\n\nClaude-Session: https://claude.ai/code/session_0113Qdsq422uJFkeWLKh4rGQ", "https://claude.ai/code/session_0113Qdsq422uJFkeWLKh4rGQ")]
    [InlineData("Fix it\r\n\r\nClaude-Session: https://claude.ai/code/session_abc\r\n", "https://claude.ai/code/session_abc")]        // CRLF
    [InlineData("A\n\nClaude-Session: https://claude.ai/code/session_old\nClaude-Session: https://claude.ai/code/session_new", "https://claude.ai/code/session_new")] // last wins
    [InlineData("Squash (#12)\n\n* part one\nClaude-Session: https://claude.ai/code/session_mid\n\n---------\nCo-authored-by: x", "https://claude.ai/code/session_mid")] // mid-body
    [InlineData("No trailer here", null)]
    [InlineData("", null)]
    [InlineData("Claude-Session: http://claude.ai/code/session_abc", null)]                      // not https
    [InlineData("Claude-Session: https://claude.ai.evil.com/code/session_abc", null)]            // look-alike host
    [InlineData("Claude-Session: https://evil.com/?https://claude.ai/code/session_abc", null)]   // address inside another
    [InlineData("Claude-Session: https://claudexai/code/session_abc", null)]                     // the dot is a dot
    [InlineData("Claude-Session: https://claude.ai/code/session_abc/../../settings", null)]      // extra path
    [InlineData("Claude-Session: https://claude.ai/code/session_abc?next=https://evil.com", null)]
    [InlineData("Claude-Session: https://claude.ai/code/session_abc\" onclick=\"x", null)]
    [InlineData("Claude-Session: https://claude.ai/code/session_", null)]                        // no id
    [InlineData("see Claude-Session: https://claude.ai/code/session_abc", null)]                 // not a trailer line
    [InlineData("claude-session: https://claude.ai/code/session_abc", null)]                     // the trailer's own spelling
    public void TheSessionLinkIsTakenOnlyFromAStrictTrailer(string message, string? url) => Assert.Equal(url, WorkTracks.SessionUrl(message));

    [Fact]
    public void AnOverlongSessionIdIsRejected() =>
        Assert.Null(WorkTracks.SessionUrl("Claude-Session: https://claude.ai/code/session_" + new string('a', 65)));

    [Fact]
    public async Task OnlyTheSessionLinkReachesThePhoneNeverTheMessage()
    {
        var (store, monitor) = Start(["S: DevResearching/nav"], gh: Gh([]));
        await monitor.PollAsync(CancellationToken.None);
        var text = JsonSerializer.Serialize(monitor.ForPhone(store.Get()), Web);
        Assert.Contains("\"sessionUrl\":\"https://claude.ai/code/session_017tjsPvg9zgpayqUjXXYrgc\"", text);
        Assert.DoesNotContain("internal note", text); // the body of the commit message stays on the computer
        Assert.Contains("\"sessionUrl\":null", text);  // a commit without the trailer: no link, so no button
    }

    [Fact]
    public void TheDetailsRequestAsksForTheMessage() =>
        Assert.Contains("messageHeadline message", WorkTracksQuery.BuildDetails(Picks(), new()).Query);

    // ---------------------------------------------------------------- WT-4: pull requests

    [Fact]
    public void DetailsAskForThePullRequestAndCiUnlessTurnedOff()
    {
        var (query, _) = WorkTracksQuery.BuildDetails(Picks(), new());
        var i = SimIndex(Picks());
        // in an alias of its own per branch, on the same ref variable as bK
        Assert.Contains($"p1: ref(qualifiedName:$r{i}_1)", query);
        Assert.Contains("prOpen: associatedPullRequests(first:1, states:[OPEN], orderBy:{field:UPDATED_AT, direction:DESC})", query);
        Assert.Contains("prLast: associatedPullRequests(first:1, orderBy:{field:UPDATED_AT, direction:DESC})", query);
        Assert.Contains("number state isDraft reviewDecision repository { nameWithOwner }", query);
        Assert.Contains("statusCheckRollup { state }", query);
        Assert.DoesNotMatch(@"(?s)b\d+: ref\(qualifiedName:\$r\d+_\d+\) \{ name\n(?:(?!\n    [bp]\d+:).)*associatedPullRequests", query);
        var (bare, _) = WorkTracksQuery.BuildDetails(Picks(), new(Pr: false));
        Assert.DoesNotContain("associatedPullRequests", bare);
        Assert.DoesNotContain("statusCheckRollup", bare);
        Assert.Contains("compare(", bare); // the other parts stay
    }

    [Fact]
    public void ThePullRequestAndCiAreRead()
    {
        var picks = Picks();
        var sim = WorkTracksQuery.ParseDetails(DetailsAnswer("d" + SimIndex(picks)), picks).Repos.Single(r => r.Repo == "Kanan99/sim");
        Assert.Equal(new TrackPr("Kanan99/sim", 42, "OPEN", false, "APPROVED", "SUCCESS"), sim.Branches[0].Pr);
        Assert.Null(sim.Branches[1].Pr); // no pull request
    }

    [Theory]
    [InlineData("MERGED", true, "CHANGES_REQUESTED", "FAILURE", "MERGED", true, "CHANGES_REQUESTED", "FAILURE")]
    [InlineData("CLOSED", false, "REVIEW_REQUIRED", "PENDING", "CLOSED", false, "REVIEW_REQUIRED", "PENDING")]
    [InlineData("OPEN", false, null, null, "OPEN", false, null, null)]
    [InlineData("OPEN", false, "SOMETHING_NEW", "WEIRD", "OPEN", false, null, null)] // unknown values are dropped
    public void PullRequestValuesAreKeptOnlyFromGitHubsOwnSets(string state, bool draft, string? review, string? ci,
        string eState, bool eDraft, string? eReview, string? eCi)
    {
        var pr = Parse(PrRef(last: PrNode(7, state, draft, review), ci: ci))!;
        Assert.Equal((eState, eDraft, eReview, eCi), (pr.State, pr.Draft, pr.Review, pr.Ci));
    }

    [Theory]
    [InlineData(0, "OPEN", "Kanan99/sim")]
    [InlineData(-3, "OPEN", "Kanan99/sim")]
    [InlineData(5, "DRAFTED", "Kanan99/sim")]
    [InlineData(5, "OPEN", "not a repo")]
    [InlineData(5, "OPEN", "evil.com/../x")]
    public void AnUnusablePullRequestIsLeftOut(int number, string state, string repo) =>
        Assert.Null(Parse(PrRef(last: PrNode(number, state, repo: repo), ci: "SUCCESS")));

    [Fact]
    public void CiWithoutAPullRequestIsNotSent() => Assert.Null(Parse(PrRef(ci: "FAILURE")));

    [Fact]
    public void AForkPullRequestKeepsItsOwnRepository() =>
        Assert.Equal("upstream/sim", Parse(PrRef(last: PrNode(repo: "upstream/sim")))!.Repo);

    [Fact]
    public void AnOpenPullRequestWinsOverAClosedOneTouchedLater() =>
        Assert.Equal((11, "OPEN"), Parse(PrRef(open: PrNode(11), last: PrNode(10, "CLOSED"))) is { } pr ? (pr.Number, pr.State) : default);

    [Fact]
    public void WithoutAnOpenOneTheLatestMergedOneIsKept() =>
        Assert.Equal("MERGED", Parse(PrRef(last: PrNode(5, "MERGED")))!.State);

    [Fact]
    public void APullRequestErrorKeepsTheBranchAndIsReportedApart()
    {
        // associatedPullRequests is non-null in GitHub's schema: a denied read nulls its whole ref, here pK, never bK
        var picks = Picks();
        var alias = "d" + SimIndex(picks);
        var json = Data(new JsonObject { [alias] = new JsonObject { ["b1"] = Detail(Now.AddHours(-1), "s"), ["p1"] = null } },
            new JsonArray(new JsonObject
            {
                ["type"] = "FORBIDDEN",
                ["path"] = new JsonArray(alias, "p1", "prOpen"),
                ["message"] = "Resource not accessible by personal access token",
            }));
        var (repos, _, prError) = WorkTracksQuery.ParseDetails(json, picks);
        var sim = repos.Single(r => r.Repo == "Kanan99/sim");
        Assert.Null(sim.Error);
        Assert.Null(Assert.Single(sim.Branches).Pr);
        Assert.Equal("Resource not accessible by personal access token", prError);
    }

    [Fact]
    public async Task APullRequestErrorBecomesANoteNotAFailure()
    {
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: (args, _) =>
        {
            if (args[3].Contains("viewer")) return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, DiscoveryAnswer(), ""));
            var alias = SimAlias(args[3]);
            var json = Data(new JsonObject { [alias] = new JsonObject { ["b1"] = Detail(Now.AddHours(-3), "s"), ["p1"] = null } },
                new JsonArray(new JsonObject { ["path"] = new JsonArray(alias, "p1", "prOpen"), ["message"] = "Resource not accessible by integration" }));
            return Task.FromResult(new WorkTracksMonitor.GhAnswer(1, json, ""));
        });
        await monitor.PollAsync(CancellationToken.None);
        Assert.Null(monitor.Raw!.Error);
        Assert.Contains(monitor.Raw.Notes, n => n == "Pull requests: GitHub answered Resource not accessible by integration");
        Assert.Single(monitor.Raw.Repos.Single(r => r.Repo == "Kanan99/sim").Branches);
    }

    [Fact]
    public void ASchemaErrorAboutHandoffIsNotMistakenForAMissingFile()
    {
        // a validation error's path starts at "query" and also ends in the alias "handoff": it must reach MissingField
        var json = """{"errors":[{"path":["query","d0","b1","target","... on Commit","handoff"],"extensions":{"code":"undefinedField"},"message":"Field 'file' doesn't exist on type 'Commit'"}]}""";
        var ex = Assert.Throws<InvalidOperationException>(() => WorkTracksQuery.ParseDetails(json, Picks()));
        Assert.Equal("file", WorkTracksQuery.MissingField(ex.Message));
    }

    [Fact]
    public void TheQueryGoesToGhOnStandardInput()
    {
        var (query, vars) = WorkTracksQuery.BuildDetails(Picks(), new());
        var args = new List<string> { "api", "graphql", "-f", "query=" + query };
        foreach (var v in vars) { args.Add("-f"); args.Add(v.Key + "=" + v.Value); }
        var (list, stdin) = WorkTracksMonitor.GhCommand(args);
        Assert.Equal(query, stdin);
        Assert.Equal(["api", "graphql", "-F", "query=@-"], list.Take(4));
        Assert.Single(list, a => a.StartsWith("query=", StringComparison.Ordinal)); // only "query=@-": the text is not on the line
        Assert.Equal(args.Skip(4), list.Skip(4)); // the variables stay arguments, still -f (never read as @file)
        // a variable that happens to start with "query=" is not taken for the query
        Assert.Equal(["-f", "n0=query=x"], WorkTracksMonitor.GhCommand(["-f", "n0=query=x"]).Args);
    }

    [Fact]
    public void AtTheBranchCapTheCommandLineStaysUnderWindowsLimit()
    {
        var now = Now;
        var picks = Enumerable.Range(0, 3).Select(r => new WorkTracksQuery.Pick(
            new WorkTracksQuery.RepoInfo($"SomeLongOwnerName-{r}/some-repository-name-{r}", "main", now, false, [], false, null),
            Enumerable.Range(0, WorkTracksQuery.MaxBranchesPerRepo).Select(k => $"feat/RL-{k}-a-fairly-long-branch-name").ToList(), 0)).ToList();
        var (query, vars) = WorkTracksQuery.BuildDetails(picks, new());
        var args = new List<string> { "api", "graphql", "-f", "query=" + query };
        foreach (var v in vars) { args.Add("-f"); args.Add(v.Key + "=" + v.Value); }
        var (list, _) = WorkTracksMonitor.GhCommand(args);
        Assert.True(query.Length > 32_767); // the reason it goes on standard input
        Assert.True(list.Sum(a => a.Length + 3) + 260 < 32_767, "command line " + list.Sum(a => a.Length + 3));
    }

    /// <summary>The pull request ParseDetails reads from one branch's pull request alias (sim's feat/RL-14, p1).</summary>
    private static TrackPr? Parse(JsonObject prRef)
    {
        var picks = Picks();
        var alias = "d" + SimIndex(picks);
        var json = Data(new JsonObject { [alias] = new JsonObject { ["b1"] = Detail(Now.AddHours(-1), "s"), ["p1"] = prRef } });
        var (repos, _, prError) = WorkTracksQuery.ParseDetails(json, picks);
        Assert.Null(prError);
        return repos.Single(r => r.Repo == "Kanan99/sim").Branches.Single().Pr;
    }

    [Fact]
    public async Task WithoutPullRequestFieldsTheDetailsAreAskedAgainWithoutThem()
    {
        var queries = new List<string>();
        var details = 0;
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: (args, _) =>
        {
            queries.Add(args[3]);
            if (args[3].Contains("viewer")) return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, DiscoveryAnswer(), ""));
            return Task.FromResult(++details == 1
                ? new WorkTracksMonitor.GhAnswer(1, """{"errors":[{"message":"Field 'associatedPullRequests' doesn't exist on type 'Ref'"}]}""", "")
                : new WorkTracksMonitor.GhAnswer(0, DetailsAnswer(SimAlias(args[3])), ""));
        });
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(3, queries.Count);
        Assert.DoesNotContain("associatedPullRequests", queries[2]);
        Assert.DoesNotContain("statusCheckRollup", queries[2]);
        Assert.Contains("HANDOFF", queries[2]);
        Assert.Contains(monitor.Raw!.Notes, n => n.Contains("Pull requests and CI are off"));
        Assert.Null(monitor.Raw.Error);
    }

    [Fact]
    public async Task EveryPartCanBeDroppedInOnePoll()
    {
        var errors = new Queue<string>(["Field 'file' doesn't exist on type 'Commit'", "Field 'compare' doesn't exist on type 'Ref'",
            "Field 'statusCheckRollup' doesn't exist on type 'Commit'"]);
        var queries = new List<string>();
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: (args, _) =>
        {
            queries.Add(args[3]);
            if (args[3].Contains("viewer")) return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, DiscoveryAnswer(), ""));
            return Task.FromResult(errors.Count > 0
                ? new WorkTracksMonitor.GhAnswer(1, new JsonObject { ["errors"] = new JsonArray(new JsonObject { ["message"] = errors.Dequeue() }) }.ToJsonString(), "")
                : new WorkTracksMonitor.GhAnswer(0, DetailsAnswer(SimAlias(args[3])), ""));
        });
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(5, queries.Count); // discovery, then the details four times
        Assert.Null(monitor.Raw!.Error);
        Assert.Equal(3, monitor.Raw.Notes.Count);
    }

    [Fact]
    public async Task ThePullRequestReachesThePhoneInCamelCase()
    {
        var (store, monitor) = Start(["S: DevResearching/nav"], gh: Gh([]));
        await monitor.PollAsync(CancellationToken.None);
        var text = JsonSerializer.Serialize(monitor.ForPhone(store.Get()), Web);
        Assert.Contains("\"pr\":{\"repo\":\"Kanan99/sim\",\"number\":42,\"state\":\"OPEN\",\"draft\":false,\"review\":\"APPROVED\",\"ci\":\"SUCCESS\"}", text);
        Assert.Contains("\"pr\":null", text);
    }

    // ---------------------------------------------------------------- WT-5: more branches, timeouts, per-widget sections

    [Fact]
    public void DiscoveryAsksForTheNextPageAndKeepsItsCursor()
    {
        Assert.Contains("pageInfo { hasNextPage endCursor }", WorkTracksQuery.BuildDiscovery([]).Query);
        var json = Data(new JsonObject
        {
            ["viewer"] = new JsonObject { ["login"] = "Kanan99", ["repositories"] = new JsonObject { ["nodes"] = new JsonArray(
                Repo("Kanan99/big", Now, branches: [("a", Now)], total: 250, cursor: "Y3Vyc29yOjEwMA=="),
                Repo("Kanan99/small", Now, branches: [("a", Now)])) } },
        });
        var repos = WorkTracksQuery.ParseDiscovery(json, []).Repos;
        Assert.Equal(("Y3Vyc29yOjEwMA==", true), (repos[0].Cursor, repos[0].More));
        Assert.Equal((null, false), (repos[1].Cursor, repos[1].More));
    }

    [Fact]
    public void TheNextPageIsAskedWithTheCursorAsAVariable()
    {
        var big = new WorkTracksQuery.RepoInfo("Kanan99/big", "main", Now, false, [("a", Now)], true, null, "abc\"){x}");
        var (query, vars) = WorkTracksQuery.BuildMoreRefs([big]);
        Assert.Contains("m0: repository(owner:$o0, name:$n0) { refs(refPrefix:\"refs/heads/\", first:100, after:$c0)", query);
        Assert.DoesNotContain("abc", query);
        Assert.Contains(vars, v => v.Key == "c0" && v.Value == "abc\"){x}");
    }

    [Fact]
    public void ANextPageAddsItsBranchesAndAMissingOneIsKeptAndReported()
    {
        var a = new WorkTracksQuery.RepoInfo("Kanan99/a", "main", Now, false, [("x", Now)], true, null, "c1");
        var b = new WorkTracksQuery.RepoInfo("Kanan99/b", "main", Now, false, [("y", Now)], true, null, "c2");
        var json = Data(new JsonObject
        {
            ["m0"] = Repo("Kanan99/a", Now, branches: [("x2", Now.AddHours(-1))], total: 250, cursor: "c1b"),
            ["m1"] = null,
        }, new JsonArray(new JsonObject { ["path"] = new JsonArray("m1"), ["message"] = "Something went wrong" }));
        var (repos, _, error) = WorkTracksQuery.ParseMoreRefs(json, [a, b]);
        Assert.Equal(["x", "x2"], repos[0].Branches.Select(x => x.Name));
        Assert.Equal(("c1b", true), (repos[0].Cursor, repos[0].More));
        Assert.Equal((null, true), (repos[1].Cursor, repos[1].More)); // not asked again, still flagged
        Assert.Equal("Something went wrong", error);
    }

    /// <summary>Discovery: the listed Kanan99/big with a recent branch only on page <paramref name="recentOnPage"/> (pages "p1", "p2", …).</summary>
    private static Func<IReadOnlyList<string>, CancellationToken, Task<WorkTracksMonitor.GhAnswer>> Paged(List<string> queries, int recentOnPage,
        int pages = 5, bool failPaging = false) => (args, _) =>
    {
        var q = args[3];
        queries.Add(q);
        string Cursor(int page) => page < pages ? "p" + page : null!;
        int Total(int page) => page < pages ? 100 * pages : 1; // the last page: GitHub says no next page
        (string, DateTimeOffset)[] Page(int page) => [($"b{page}", page == recentOnPage ? Now.AddHours(-2) : Now.AddDays(-60))];
        if (q.Contains("viewer"))
            return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, Data(new JsonObject
            {
                ["viewer"] = new JsonObject { ["login"] = "Kanan99", ["repositories"] = new JsonObject { ["nodes"] = new JsonArray() } },
                ["l0"] = Repo("Kanan99/big", Now.AddHours(-2), branches: Page(1), total: Total(1), cursor: Cursor(1)),
            }), ""));
        if (q.Contains("m0: repository"))
        {
            if (failPaging) return Task.FromResult(new WorkTracksMonitor.GhAnswer(1, "", "HTTP 502: Bad Gateway"));
            var page = int.Parse(args[args.ToList().FindIndex(a => a.StartsWith("c0=")) is var k and >= 0 ? k : 0]["c0=p".Length..]) + 1;
            return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, Data(new JsonObject
            { ["m0"] = Repo("Kanan99/big", Now, branches: Page(page), total: Total(page), cursor: Cursor(page)) }), ""));
        }
        var alias = SimAlias(q.Replace("Kanan99/big", ""));
        var details = new JsonObject();
        for (var b = 0; args.Contains($"-f") && args.Any(a => a.StartsWith($"r0_{b}=")); b++) details["b" + b] = Detail(Now.AddHours(-2), "work");
        return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, Data(new JsonObject { [alias] = details }), ""));
    };

    [Fact]
    public async Task ARecentBranchOnTheThirdPageIsFound()
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["S: Kanan99/big"], gh: Paged(queries, recentOnPage: 3));
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(2, queries.Count(q => q.Contains("m0: repository"))); // pages 2 and 3, then no more
        var big = Assert.Single(monitor.Raw!.Repos);
        Assert.Equal("b3", Assert.Single(big.Branches).Name);
        Assert.True(big.More); // 500 branches: beyond the third page is still unread
        Assert.Equal(3, big.Checked);
        Assert.Null(monitor.Raw.Error);
    }

    [Fact]
    public async Task PagingStopsWhenThereIsNoNextPage()
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["S: Kanan99/big"], gh: Paged(queries, recentOnPage: 2, pages: 2));
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(1, queries.Count(q => q.Contains("m0: repository")));
        Assert.False(monitor.Raw!.Repos[0].More);
        Assert.Equal("b2", Assert.Single(monitor.Raw.Repos[0].Branches).Name);
    }

    [Fact]
    public async Task AFailedPageIsANoteNotAFailedPoll()
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["S: Kanan99/big"], gh: Paged(queries, recentOnPage: 1, failPaging: true));
        await monitor.PollAsync(CancellationToken.None);
        Assert.Null(monitor.Raw!.Error);
        Assert.Contains(monitor.Raw.Notes, n => n.StartsWith("More than 100 branches: gh: HTTP 502"));
        Assert.Equal("b1", Assert.Single(monitor.Raw.Repos[0].Branches).Name);
        Assert.True(monitor.Raw.Repos[0].More);
        Assert.Equal(1, monitor.Raw.Repos[0].Checked); // the phone says how many were read, not 300
    }

    /// <summary>
    /// Discovery: four listed repositories a, b, c, d, each with one recent branch. Details: the request for several
    /// repositories times out; one repository alone answers, except those in <paramref name="slow"/>, which time out too.
    /// </summary>
    private static Func<IReadOnlyList<string>, CancellationToken, Task<WorkTracksMonitor.GhAnswer>> Slow(List<string> queries, params string[] slow) => (args, _) =>
    {
        var q = args[3];
        queries.Add(q);
        if (q.Contains("viewer"))
        {
            var data = new JsonObject { ["viewer"] = new JsonObject { ["login"] = "Kanan99", ["repositories"] = new JsonObject { ["nodes"] = new JsonArray() } } };
            var names = "abcd";
            for (var i = 0; i < 4; i++) data["l" + i] = Repo("Kanan99/" + names[i], Now.AddHours(-i - 1), branches: [("feat/w", Now.AddHours(-i - 1))]);
            return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, Data(data), ""));
        }
        var aliases = System.Text.RegularExpressions.Regex.Matches(q, @"(d\d+): repository").Select(m => m.Groups[1].Value).ToList();
        var repo = args.First(a => a.StartsWith("n" + aliases[0][1..] + "="))[(aliases[0].Length + 1)..];
        if (aliases.Count > 1 || slow.Contains(repo)) throw new TimeoutException("gh timed out");
        return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, Data(new JsonObject { [aliases[0]] = new JsonObject { ["b0"] = Detail(Now.AddHours(-1), "work on " + repo) } }), ""));
    };

    [Fact]
    public async Task ATimedOutDetailsRequestIsAskedPerRepository()
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["S: Kanan99/a Kanan99/b Kanan99/c Kanan99/d"], other: false, gh: Slow(queries, "b"));
        await monitor.PollAsync(CancellationToken.None);
        var snap = monitor.Raw!;
        Assert.Null(snap.Error);
        Assert.Equal(1 + 1 + 4, queries.Count); // discovery, all at once, then each
        Assert.Equal(["work on a", null, "work on c", "work on d"], snap.Repos.Select(r => r.Branches.FirstOrDefault()?.Subject));
        Assert.Equal("gh timed out", snap.Repos[1].Error);
        Assert.Contains(snap.Notes, n => n.Contains("one repository at a time"));
        Assert.Equal(Now + WorkTracksMonitor.PollEvery, monitor.NextPoll);
    }

    [Fact]
    public async Task AfterTwoMoreTimeoutsTheRestAreNotAsked()
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["S: Kanan99/a Kanan99/b Kanan99/c Kanan99/d"], other: false, gh: Slow(queries, "b", "c"));
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(1 + 1 + 3, queries.Count);
        Assert.Equal([null, "gh timed out", "gh timed out", "GitHub timed out"], monitor.Raw!.Repos.Select(r => r.Error));
        Assert.Null(monitor.Raw.Error);
    }

    [Fact]
    public async Task GitHubsOwnTimeoutAlsoLeadsToAskingPerRepository()
    {
        var queries = new List<string>();
        var slow = Slow(queries);
        var (_, monitor) = Start(["S: Kanan99/a Kanan99/b Kanan99/c Kanan99/d"], other: false, gh: (args, ct) =>
        {
            if (!args[3].Contains("viewer") && System.Text.RegularExpressions.Regex.Matches(args[3], @"d\d+: repository").Count > 1)
            {
                queries.Add(args[3]);
                return Task.FromResult(new WorkTracksMonitor.GhAnswer(1, """{"data":null,"errors":[{"message":"Something went wrong while executing your query. This may be the result of a timeout, or it could be a GitHub bug."}]}""", ""));
            }
            return slow(args, ct);
        });
        await monitor.PollAsync(CancellationToken.None);
        Assert.Null(monitor.Raw!.Error);
        Assert.Equal(1 + 1 + 4, queries.Count);
        Assert.All(monitor.Raw.Repos, r => Assert.Single(r.Branches));
    }

    [Theory]
    [InlineData("gh timed out", true)]
    [InlineData("Something went wrong while executing your query. This may be the result of a timeout, or it could be a GitHub bug.", true)]
    [InlineData("gh: We couldn't respond to your request in time. Sorry about that. (HTTP 504)", true)]
    [InlineData("gh: HTTP 502: Bad Gateway", true)]
    [InlineData("gh: API rate limit exceeded", false)]
    [InlineData("Could not resolve to a Repository", false)]
    public void TimeoutsAreRecognised(string message, bool timeout) => Assert.Equal(timeout, WorkTracksMonitor.IsTimeout(message));

    [Fact]
    public async Task WhenNoRepositoryAnswersThePollFailsAndKeepsTheLastList()
    {
        var queries = new List<string>();
        var slow = false;
        var fast = Slow(queries);
        var stuck = Slow(queries, "a", "b", "c", "d");
        var (_, monitor) = Start(["S: Kanan99/a Kanan99/b Kanan99/c Kanan99/d"], other: false, gh: (args, ct) => (slow ? stuck : fast)(args, ct));
        // a first poll in one go is impossible with Slow (several repositories time out together): per repository, all answer
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(4, monitor.Raw!.Repos.Count(r => r.Branches.Count == 1));
        slow = true;
        _time.Now += TimeSpan.FromMinutes(3);
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal("gh timed out", monitor.Raw.Error);
        Assert.Equal(4, monitor.Raw.Repos.Count(r => r.Branches.Count == 1)); // the last list stays
        Assert.Equal(_time.Now + WorkTracksMonitor.PollEvery, monitor.NextPoll); // and the poll backs off as a failure
    }

    [Fact]
    public async Task ARateLimitWhileAskingPerRepositoryStopsAndWaits()
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["S: Kanan99/a Kanan99/b Kanan99/c Kanan99/d"], other: false, gh: (args, ct) =>
        {
            var q = args[3];
            if (q.Contains("viewer") || System.Text.RegularExpressions.Regex.Matches(q, @"d\d+: repository").Count > 1) return Slow(queries)(args, ct);
            queries.Add(q);
            return Task.FromResult(new WorkTracksMonitor.GhAnswer(1, "", "gh: API rate limit exceeded for user ID 1."));
        });
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(1 + 1 + 1, queries.Count); // the first repository alone hit the limit: no more requests
        Assert.Contains("rate limit", monitor.Raw!.Error);
    }

    [Fact]
    public void ANextPageWhoseRefsCameBackNullIsAFailedPage()
    {
        var a = new WorkTracksQuery.RepoInfo("Kanan99/a", "main", Now, false, [("x", Now)], true, null, "c1");
        var json = Data(new JsonObject { ["m0"] = new JsonObject { ["refs"] = null } },
            new JsonArray(new JsonObject { ["path"] = new JsonArray("m0", "refs"), ["message"] = "Something went wrong while executing your query." }));
        var (repos, _, error) = WorkTracksQuery.ParseMoreRefs(json, [a]);
        Assert.Equal((null, true), (repos[0].Cursor, repos[0].More)); // still flagged, not asked again
        Assert.Equal("Something went wrong while executing your query.", error);
    }

    [Fact]
    public async Task AnOldUnlistedRepositoryIsNotPaged()
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: (args, _) =>
        {
            queries.Add(args[3]);
            return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, Data(new JsonObject
            {
                ["viewer"] = new JsonObject { ["login"] = "Kanan99", ["repositories"] = new JsonObject { ["nodes"] = new JsonArray(
                    Repo("Kanan99/old-big", Now.AddDays(-60), branches: [("a", Now.AddDays(-60))], total: 500, cursor: "c")) } },
                ["l0"] = Repo("DevResearching/nav", Now.AddDays(-50), main: "develop", branches: [("develop", Now.AddDays(-50))]),
            }), ""));
        });
        await monitor.PollAsync(CancellationToken.None);
        Assert.Single(queries); // discovery only: nothing to page, nothing recent
    }

    [Fact]
    public async Task AnUnexpectedErrorIsShownAndBacksOff()
    {
        // a bug inside the poll, not a GitHub answer (those are handled where they arise): the clock throws once
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: Gh([]));
        _time.ThrowNext = true;
        await monitor.PollSafelyAsync(CancellationToken.None);
        Assert.Equal("Unexpected error: boom", monitor.Raw!.Error);
        Assert.Equal(Now + WorkTracksMonitor.PollEvery, monitor.NextPoll); // backed off like a failure: not every 15 seconds
        Assert.False(monitor.Due(woke: false));
    }

    [Fact]
    public async Task AnEditSavedDuringAFailingPollIsStillPolled()
    {
        ConfigStore? store = null;
        var (st, monitor) = Start(["S: DevResearching/nav"], gh: (args, ct) =>
        {
            // the user saves new sections while discovery runs; then something unexpected breaks the poll
            var json = JsonNode.Parse(File.ReadAllText(store!.Path))!;
            json["pages"]![1]!["widgets"]![0]!["options"]!["sections"] = new JsonArray("S: DevResearching/nav, Kanan99/sim");
            Assert.Null(store.Save(json.ToJsonString()));
            // a name without an owner, which GitHub never sends: building the details request then throws
            return Task.FromResult(new WorkTracksMonitor.GhAnswer(0, Data(new JsonObject
            {
                ["viewer"] = new JsonObject { ["login"] = "Kanan99", ["repositories"] = new JsonObject { ["nodes"] = new JsonArray(
                    Repo("broken", Now.AddHours(-1), branches: [("feat/x", Now.AddHours(-1))])) } },
            }), ""));
        });
        store = st;
        await monitor.PollSafelyAsync(CancellationToken.None);
        Assert.StartsWith("Unexpected error", monitor.Raw!.Error);
        _time.Now = Now.AddSeconds(31);
        Assert.True(monitor.Due(woke: false)); // the new list has not been polled: it is, after the 30-second gap
    }

    [Fact]
    public async Task ADiscoveryTimeoutStillFailsThePoll()
    {
        var (_, monitor) = Start(["S: Kanan99/a"], gh: (_, _) => throw new TimeoutException("gh timed out"));
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal("gh timed out", monitor.Raw!.Error);
        Assert.Equal(Now + WorkTracksMonitor.PollEvery, monitor.NextPoll); // the first failure waits 3 minutes, then 6, 12 …
    }

    [Fact]
    public async Task AWidgetGetsItsOwnSectionsAndErrors()
    {
        var (store, monitor) = Start(["BML: DevResearching/nav, not-a-repo", "DFC: Kanan99/sim"], gh: Gh([]));
        await monitor.PollAsync(CancellationToken.None);
        var text = JsonSerializer.Serialize(monitor.ForPhone(store.Get(), null, "p/t"), Web);
        var node = JsonNode.Parse(text)!;
        Assert.Equal("BML", (string?)node["widget"]!["sections"]![0]!["name"]);
        Assert.Equal("DevResearching/nav", (string?)node["widget"]!["sections"]![0]!["repos"]![0]);
        Assert.Equal("BML: not an owner/repo: not-a-repo", (string?)node["widget"]!["errors"]![0]);
        Assert.Equal("BML: not an owner/repo: not-a-repo", (string?)node["configErrors"]![0]);
        // no key, or one that is not a Work tracks widget this phone shows: no "widget", every widget's errors
        Assert.Null(JsonNode.Parse(JsonSerializer.Serialize(monitor.ForPhone(store.Get()), Web))!["widget"]);
        Assert.Null(JsonNode.Parse(JsonSerializer.Serialize(monitor.ForPhone(store.Get(), null, "p/other"), Web))!["widget"]);
    }

    [Fact]
    public void AWidgetsRepositoryPastTheOverallCapIsReportedOnThatWidget()
    {
        var json = JsonSerializer.Serialize(new
        {
            pages = new[]
            {
                new { id = "home", title = "Home", enabled = true, widgets = new object[]
                {
                    new { id = "a", type = "worktracks", x = 0, y = 0, w = 6, h = 6, options = new { sections = new[] { "A: " + string.Join(",", Enumerable.Range(0, 30).Select(i => $"o/r{i}")) } } },
                    new { id = "b", type = "worktracks", x = 6, y = 0, w = 6, h = 6, options = new { sections = new[] { "B: o/late" } } },
                } },
            },
        });
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        var cfg = new ConfigStore(path).Get();
        var b = cfg.Widgets(enabledPagesOnly: true).Single(w => w.Id == "b");
        var (sections, errors) = WorkTracks.WidgetSections(cfg, b);
        Assert.Equal(["o/late"], sections.Single().Repos);
        Assert.Equal(["o/late: not polled, only 30 listed repositories are"], errors);
        Assert.Empty(WorkTracks.WidgetSections(cfg, cfg.Widgets(enabledPagesOnly: true).Single(w => w.Id == "a")).Errors);
    }

    // ---------------------------------------------------------------- WT-6: task prefixes

    private static (List<string> Prefixes, List<string> Errors) Prefixes(string json) =>
        WorkTracks.ParseTaskPrefixes(json == "missing" ? null : JsonDocument.Parse(json).RootElement.Clone());

    [Theory]
    [InlineData("missing", "RL,DEP,D,X")]
    [InlineData("null", "RL,DEP,D,X")]
    [InlineData("\"RL, OPS  ML\"", "RL,OPS,ML")]
    [InlineData("\"\"", "")]
    [InlineData("\" , \"", "")]
    [InlineData("[\"ABC\", \" DEP \"]", "ABC,DEP")]
    [InlineData("\"RL,RL\"", "RL")]
    [InlineData("\"RL\u00a0DEP\ufeffX\"", "RL,DEP,X")] // the phone's /[\s,]+/: no-break space, BOM
    public void TaskPrefixesAreRead(string json, string expected)
    {
        var (prefixes, errors) = Prefixes(json);
        Assert.Equal(expected, string.Join(",", prefixes));
        Assert.Empty(errors);
    }

    [Fact]
    public void ABadTaskPrefixIsReportedAndLeftOut()
    {
        var (prefixes, errors) = Prefixes("\"RL, ml, X1, TOOLONG, É, D\"");
        Assert.Equal(["RL", "D"], prefixes);
        Assert.Equal("Task prefixes: not 1 to 6 capital letters: ml, X1, TOOLONG, É", Assert.Single(errors));
    }

    [Fact]
    public void TaskPrefixesAreCapped()
    {
        var many = string.Join(",", Enumerable.Range(0, 25).Select(i => new string((char)('A' + i), 2)));
        var (prefixes, errors) = Prefixes("\"" + many + "\"");
        Assert.Equal(WorkTracks.MaxTaskPrefixes, prefixes.Count);
        Assert.Contains($"only the first {WorkTracks.MaxTaskPrefixes}", Assert.Single(errors));
    }

    [Theory]
    [InlineData("OPS-12 and RL-3", "OPS", "OPS-12")]
    [InlineData("OPS-12 and RL-3", "OPS,RL", "OPS-12,RL-3")]
    [InlineData("XOPS-1 OPS-12345 OPS-7", "OPS", "OPS-7")] // not inside a word, not before a fifth digit
    [InlineData("RL-3", "", "")]
    public void TaskIdsFollowThePrefixes(string text, string prefixes, string expected) =>
        Assert.Equal(expected, string.Join(",", WorkTracks.TaskIds(text, prefixes.Split(',', StringSplitOptions.RemoveEmptyEntries))));

    [Fact]
    public async Task APollFindsTheWidgetsOwnPrefixes()
    {
        // feat/RL-14 has the commits "RL-14: curriculum stages", "X-02 bump obs schema", "wip" ahead of main
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: Gh([]), taskPrefixes: "X");
        await monitor.PollAsync(CancellationToken.None);
        var b = monitor.Raw!.Repos.Single(r => r.Repo == "Kanan99/sim").Branches[0];
        Assert.Equal(["X-02"], b.Tasks);
    }

    [Fact]
    public async Task NewPrefixesPollAgain()
    {
        var (store, monitor) = Start(["S: DevResearching/nav"], gh: Gh([]), taskPrefixes: "X");
        await monitor.PollAsync(CancellationToken.None);
        _time.Now = Now.AddSeconds(31);
        Assert.False(monitor.Due(woke: false));
        var json = JsonNode.Parse(File.ReadAllText(store.Path))!;
        json["pages"]![1]!["widgets"]![0]!["options"]!["taskPrefixes"] = "X,RL";
        Assert.Null(store.Save(json.ToJsonString()));
        Assert.True(monitor.Due(woke: false));
    }

    [Fact]
    public async Task TheWidgetGetsItsPrefixesAsTheAgentReadsThem()
    {
        var (store, monitor) = Start(["S: DevResearching/nav"], gh: Gh([]), taskPrefixes: " X ,DEP  bad ");
        await monitor.PollAsync(CancellationToken.None);
        var node = JsonNode.Parse(JsonSerializer.Serialize(monitor.ForPhone(store.Get(), null, "p/t"), Web))!;
        Assert.Equal(["X", "DEP"], node["widget"]!["taskPrefixes"]!.AsArray().Select(x => (string)x!));
    }

    [Fact]
    public void BadPrefixesAreConfigErrorsOnTheWidget()
    {
        var (store, _) = Start(["S: DevResearching/nav"], taskPrefixes: "RL, rl");
        var cfg = store.Get();
        Assert.Contains("Task prefixes: not 1 to 6 capital letters: rl", WorkTracks.Sections(cfg).Errors);
        var w = cfg.Widgets(enabledPagesOnly: true).Single(x => x.Type == WorkTracks.WidgetType);
        Assert.Contains("Task prefixes: not 1 to 6 capital letters: rl", WorkTracks.WidgetSections(cfg, w).Errors);
    }

    // ---------------------------------------------------------------- WT-7: collaborators

    [Fact]
    public void DiscoveryAddsCollaboratorRepositoriesOnlyWhenAsked()
    {
        var plain = WorkTracksQuery.BuildDiscovery([]).Query;
        Assert.Contains("repositories(first:30, ownerAffiliations:[OWNER, ORGANIZATION_MEMBER], orderBy", plain);
        Assert.DoesNotContain("COLLABORATOR", plain);
        var wide = WorkTracksQuery.BuildDiscovery([], collaborators: true).Query;
        Assert.Contains("repositories(first:40, ownerAffiliations:[OWNER, ORGANIZATION_MEMBER, COLLABORATOR], orderBy", wide);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task APollAsksForCollaboratorsWhenAWidgetDoes(bool? option, bool asked)
    {
        var queries = new List<string>();
        var (_, monitor) = Start(["S: DevResearching/nav"], gh: Gh(queries), collaborators: option);
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(asked, queries[0].Contains("COLLABORATOR"));
    }

    [Fact]
    public void OneWidgetAskingIsEnough()
    {
        var json = JsonSerializer.Serialize(new
        {
            pages = new[]
            {
                new { id = "home", title = "Home", enabled = true, widgets = new object[]
                {
                    new { id = "a", type = "worktracks", x = 0, y = 0, w = 6, h = 6, options = new { sections = new[] { "A: o/a" } } },
                    new { id = "b", type = "worktracks", x = 6, y = 0, w = 6, h = 6, options = new { sections = new[] { "B: o/b" }, collaborators = true } },
                } },
            },
        });
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        Assert.True(WorkTracks.CollaboratorsWanted(new ConfigStore(path).Get()));
    }

    [Fact]
    public async Task TurningCollaboratorsOnPollsAgain()
    {
        var (store, monitor) = Start(["S: DevResearching/nav"], gh: Gh([]));
        await monitor.PollAsync(CancellationToken.None);
        _time.Now = Now.AddSeconds(31);
        Assert.False(monitor.Due(woke: false));
        var json = JsonNode.Parse(File.ReadAllText(store.Path))!;
        json["pages"]![1]!["widgets"]![0]!["options"]!["collaborators"] = true;
        Assert.Null(store.Save(json.ToJsonString()));
        Assert.True(monitor.Due(woke: false));
    }

    // ---------------------------------------------------------------- only the listed repositories

    [Theory]
    [InlineData("auto", true, true, false)]   // sections set: only theirs (also with the old default "other": true saved)
    [InlineData("auto", true, false, true)]   // no sections: everything
    [InlineData("on", true, true, true)]
    [InlineData("off", true, false, false)]
    [InlineData(null, true, true, false)]     // saved before otherRepos: the old default true counts as auto
    [InlineData(null, true, false, true)]
    [InlineData(null, false, false, false)]   // ... and a deliberate "other": false as never
    [InlineData(null, false, true, false)]
    public void OtherFollowsTheChoiceAndTheSections(string? mode, bool legacyOther, bool hasSections, bool shown)
    {
        var (store, _) = Start(hasSections ? ["S: DevResearching/nav"] : ["# none yet"], other: legacyOther, otherRepos: mode);
        Assert.Equal(shown, WorkTracks.OtherWanted(store.Get()));
    }

    [Theory]
    [InlineData("Other", true)]
    [InlineData("S, other ", true)]
    [InlineData("S", false)]
    public void OnlyNamingOtherShowsIt(string only, bool shown)
    {
        var (store, _) = Start(["S: DevResearching/nav"], otherRepos: "auto", only: only);
        Assert.Equal(shown, WorkTracks.OtherWanted(store.Get()));
    }

    [Fact]
    public async Task WithoutOtherOnlyTheListedRepositoriesAreAskedFor()
    {
        var queries = new List<string>();
        var (store, monitor) = Start(["S: DevResearching/nav"], otherRepos: "auto", gh: Gh(queries));
        await monitor.PollAsync(CancellationToken.None);
        Assert.Contains("viewer { login }", queries[0]);
        Assert.DoesNotContain("repositories(first:", queries[0]);
        Assert.Contains("l0: repository(owner:$o0, name:$n0)", queries[0]);
        Assert.Equal(["DevResearching/nav"], monitor.Raw!.Repos.Select(r => r.Repo)); // Kanan99/sim is in no section
        var phone = JsonNode.Parse(JsonSerializer.Serialize(monitor.ForPhone(store.Get()), Web))!;
        Assert.Single(phone["snapshot"]!["repos"]!.AsArray());
    }

    [Fact]
    public void TheAccountsRepositoriesAreAskedForOnlyWithOther()
    {
        Assert.Contains("repositories(first:30", WorkTracksQuery.BuildDiscovery([]).Query);
        var only = WorkTracksQuery.BuildDiscovery(["o/r"], collaborators: true, viewerRepos: false).Query;
        Assert.DoesNotContain("repositories(first:", only);
        Assert.DoesNotContain("COLLABORATOR", only);
        Assert.Contains("viewer { login }", only);
    }

    // ---------------------------------------------------------------- WT-3: alerts

    /// <summary>A repository state for the alert tracker; a branch's last commit is its "at" (or 0).</summary>
    private static WorkTracksRepoState RepoState(string repo, params (string Branch, string? State, long? At, string? Waiting)[] branches) =>
        new(repo, "main", 0, branches.Select(b => new WorkTrack(b.Branch, b.At ?? 0, null, null, "s", [], null,
            b.State is null ? null : new TrackStatus(b.State, b.Waiting, null, b.At))).ToList(), 0, false, null);

    [Fact]
    public void TheFirstLookIsSilent()
    {
        var alerts = new WorkTrackAlerts();
        Assert.Empty(alerts.Observe([RepoState("o/a", ("x", "blocked", 1_000, "Proceed"))], 1_000));
    }

    [Fact]
    public void BecomingBlockedAlertsOnceAndStayingBlockedIsSilent()
    {
        var alerts = new WorkTrackAlerts();
        alerts.Observe([RepoState("o/a", ("x", "working", 1_000, null))], 1_000);
        Assert.Equal(new TrackAlert("o/a", "x", "Proceed"), Assert.Single(alerts.Observe([RepoState("o/a", ("x", "blocked", 2_000, "Proceed"))], 200_000)));
        Assert.Empty(alerts.Observe([RepoState("o/a", ("x", "blocked", 2_000, "Proceed"))], 400_000));
    }

    [Fact]
    public void BlockedAgainAfterWorkingAlertsAgain()
    {
        var alerts = new WorkTrackAlerts();
        alerts.Observe([RepoState("o/a", ("x", "blocked", 1, "A"))], 1_000);
        Assert.Empty(alerts.Observe([RepoState("o/a", ("x", "working", 2, null))], 200_000));
        Assert.Single(alerts.Observe([RepoState("o/a", ("x", "blocked", 3, "B"))], 400_000));
    }

    [Fact]
    public void ANewQuestionFromABlockedTrackAlerts()
    {
        var alerts = new WorkTrackAlerts();
        alerts.Observe([RepoState("o/a", ("x", "blocked", 1, "A"))], 1_000);
        Assert.Single(alerts.Observe([RepoState("o/a", ("x", "blocked", 2, "A"))], 200_000));   // a new status time
        Assert.Single(alerts.Observe([RepoState("o/a", ("x", "blocked", 2, "B"))], 400_000));   // other words
    }

    [Fact]
    public void ANewBranchAlertsOnlyWhenItsBlockIsNews()
    {
        var alerts = new WorkTrackAlerts();
        alerts.Observe([RepoState("o/a", ("x", "working", 1, null))], 1_000_000);
        // a new session, blocked since the last look: news
        Assert.Equal("y", Assert.Single(alerts.Observe([RepoState("o/a", ("x", "working", 1, null), ("y", "blocked", 1_100_000, "Q"))], 1_200_000)).Branch);
        // an old branch coming into view (the window grew, a cap moved): blocked long before the last look, not news
        Assert.Empty(alerts.Observe([RepoState("o/a", ("x", "working", 1, null), ("y", "blocked", 1_100_000, "Q"), ("z", "blocked", 5_000, "old"))], 1_400_000));
    }

    [Fact]
    public void ABranchThatLeavesAndReturnsUnchangedIsSilent()
    {
        var alerts = new WorkTrackAlerts();
        alerts.Observe([RepoState("o/a", ("x", "working", 1, null))], 1_000);
        alerts.Observe([RepoState("o/a", ("x", "blocked", 2, "Q"))], 200_000);
        Assert.Empty(alerts.Observe([RepoState("o/a")], 400_000));                                // dropped out (a cap, the window)
        Assert.Empty(alerts.Observe([RepoState("o/a", ("x", "blocked", 2, "Q"))], 600_000));     // back, unchanged
    }

    [Fact]
    public void AStatusMissingOnceWithoutANewCommitChangesNothing()
    {
        var alerts = new WorkTrackAlerts();
        alerts.Observe([RepoState("o/a", ("x", "working", 1, null))], 1_000);
        Assert.Single(alerts.Observe([RepoState("o/a", ("x", "blocked", 2, "Q"))], 200_000));
        // GitHub did not answer the HANDOFF.md field this time: same last commit, no status
        var noStatus = new WorkTracksRepoState("o/a", "main", 0, [new WorkTrack("x", 2, null, null, "s", [], null)], 0, false, null);
        Assert.Empty(alerts.Observe([noStatus], 400_000));
        Assert.Empty(alerts.Observe([RepoState("o/a", ("x", "blocked", 2, "Q"))], 600_000)); // not alerted twice
    }

    [Fact]
    public void BranchNamesThatDifferOnlyInCaseAreTwoBranches()
    {
        var alerts = new WorkTrackAlerts();
        alerts.Observe([RepoState("o/a", ("Fix", "blocked", 1, "A"), ("fix", "working", 1, null))], 1_000);
        Assert.Empty(alerts.Observe([RepoState("O/A", ("Fix", "blocked", 1, "A"), ("fix", "working", 1, null))], 200_000));
        Assert.Empty(alerts.Observe([RepoState("o/a", ("Fix", "blocked", 1, "A"), ("fix", "working", 1, null))], 400_000));
    }

    [Fact]
    public void ARepositoryFirstSeenLaterAlertsOnlyForFreshBlocks()
    {
        var alerts = new WorkTrackAlerts();
        alerts.Observe([RepoState("o/a")], 1_000_000);
        // o/b failed until now, then is added: its long-blocked track is not news, a fresh one is
        Assert.Empty(alerts.Observe([RepoState("o/a"), new("o/b", "main", 0, [], 0, false, "Could not resolve")], 1_200_000));
        var found = alerts.Observe([RepoState("o/a"), RepoState("o/b", ("old", "blocked", 5_000, "Q"), ("new", "blocked", 1_150_000, "R"))], 1_400_000);
        Assert.Equal("new", Assert.Single(found).Branch);
        Assert.Single(alerts.Observe([RepoState("o/a"), RepoState("o/b", ("old", "blocked", 1_500_000, "S"), ("new", "blocked", 1_150_000, "R"))], 1_600_000));
    }

    [Fact]
    public async Task APollAlertsThePhoneWhenATrackBecomesBlocked()
    {
        var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "events.json"));
        var state = "working";
        var (_, monitor) = Start(["BML: Kanan99/sim"], push: push, gh: GhWithState(() => state));
        await monitor.PollAsync(CancellationToken.None);
        Assert.Empty(push.Since(0)); // the start-up baseline
        state = "blocked";
        await monitor.PollAsync(CancellationToken.None);
        var e = Assert.Single(push.Since(0));
        Assert.Equal("notify", e.Kind);
        var data = e.Data!.Value;
        Assert.Equal("Work tracks: needs you", data.GetProperty("title").GetString());
        Assert.Equal("BML · feat/RL-14: Proceed on plan step 3", data.GetProperty("text").GetString());
        Assert.Equal("warn", data.GetProperty("level").GetString());
        Assert.True(data.GetProperty("wake").GetBoolean()); // noon
        await monitor.PollAsync(CancellationToken.None);
        Assert.Single(push.Since(0)); // still blocked: no repeat
    }

    [Fact]
    public async Task SeveralTracksBlockedAtOnceAreOneNotification()
    {
        var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "events.json"));
        var state = "working";
        var (_, monitor) = Start(["S: DevResearching/nav"], push: push, gh: GhWithState(() => state, both: true));
        await monitor.PollAsync(CancellationToken.None);
        state = "blocked";
        await monitor.PollAsync(CancellationToken.None);
        var data = Assert.Single(push.Since(0)).Data!.Value;
        Assert.Equal("2 work tracks need you", data.GetProperty("title").GetString());
        Assert.Contains("Other · feat/RL-14", data.GetProperty("text").GetString());
        Assert.Contains("Other · fix/DEP-03", data.GetProperty("text").GetString());
    }

    [Fact]
    public async Task WithAlertsOffNothingIsSent()
    {
        var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "events.json"));
        var state = "working";
        var (_, monitor) = Start(["S: Kanan99/sim"], alerts: false, push: push, gh: GhWithState(() => state));
        await monitor.PollAsync(CancellationToken.None);
        state = "blocked";
        await monitor.PollAsync(CancellationToken.None);
        Assert.Empty(push.Since(0));
    }

    [Theory]
    [InlineData(2, false, false)]   // night: banner and buzz, the screen stays dark
    [InlineData(2, true, true)]     // night, but the widget asks to be woken
    [InlineData(23, false, false)]
    [InlineData(7, false, true)]
    public async Task AtNightTheScreenIsWokenOnlyWhenAsked(int hour, bool alertNight, bool wake)
    {
        _time.Now = new DateTimeOffset(2026, 12, 2, hour, 0, 0, TimeSpan.Zero);
        var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "events.json"));
        var state = "working";
        var (_, monitor) = Start(["S: Kanan99/sim"], alertNight: alertNight, push: push, gh: GhWithState(() => state));
        await monitor.PollAsync(CancellationToken.None);
        state = "blocked";
        _time.Now = _time.Now.AddMinutes(3);
        await monitor.PollAsync(CancellationToken.None);
        Assert.Equal(wake, Assert.Single(push.Since(0)).Data!.Value.GetProperty("wake").GetBoolean());
    }

    /// <summary>gh with sim's feat/RL-14 (and with both, fix/DEP-03 too) in the given state.</summary>
    private Func<IReadOnlyList<string>, CancellationToken, Task<WorkTracksMonitor.GhAnswer>> GhWithState(Func<string> state, bool both = false) => (args, _) =>
        Task.FromResult(new WorkTracksMonitor.GhAnswer(0, args[3].Contains("viewer") ? DiscoveryAnswer()
            : DetailsAnswer(SimAlias(args[3]), state(), both ? state() : null), ""));

    [Fact]
    public async Task TheStatusReachesThePhoneWithTheHandoffLinesOnOrOff()
    {
        foreach (var handoff in new[] { true, false })
        {
            var (store, monitor) = Start(["S: DevResearching/nav"], handoff: handoff, gh: Gh([]));
            await monitor.PollAsync(CancellationToken.None);
            var repos = JsonSerializer.SerializeToNode(monitor.ForPhone(store.Get()), Web)!["snapshot"]!["repos"]!.AsArray();
            var branch = repos.Single(r => (string)r!["repo"]! == "Kanan99/sim")!["branches"]![0]!;
            Assert.Equal("blocked", (string)branch["status"]!["state"]!);
            Assert.Equal("Proceed on plan step 3", (string)branch["status"]!["waiting"]!);
            Assert.Equal(handoff, branch["handoff"] is not null);
        }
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
        var i = SimIndex(picks);
        var (query, vars) = WorkTracksQuery.BuildDetails(picks, new());
        Assert.DoesNotContain("feat/RL-14", query);
        Assert.DoesNotContain("Kanan99", query);
        Assert.Contains($"d{i}: repository", query);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(query, @"d\d+: repository")); // nav has no picked branch
        Assert.Contains(vars, v => v.Key == $"r{i}_1" && v.Value == "refs/heads/feat/RL-14");
        Assert.Contains($"compare(headRef:$m{i})", query);
        Assert.Contains("file(path:\"HANDOFF.md\")", query);
        var (bare, bareVars) = WorkTracksQuery.BuildDetails(picks, new(Compare: false, Handoff: false));
        Assert.DoesNotContain("compare", bare);
        Assert.DoesNotContain("HANDOFF", bare);
        Assert.DoesNotContain(bareVars, v => v.Key == $"m{i}");
    }

    [Fact]
    public void DetailsAreReadWithAheadBehindSwapped()
    {
        var picks = Picks();
        var (repos, rate, _) = WorkTracksQuery.ParseDetails(DetailsAnswer("d" + SimIndex(picks)), picks);
        var sim = repos.Single(r => r.Repo == "Kanan99/sim");
        Assert.Null(sim.Error);
        Assert.True(sim.More);
        // claude/new was deleted between the two requests: left out
        Assert.Equal(["feat/RL-14", "fix/DEP-03"], sim.Branches.Select(b => b.Name));
        var b = sim.Branches[0];
        Assert.Equal((3, 1), (b.Ahead!.Value, b.Behind!.Value)); // compare(): aheadBy 1 = default branch ahead = branch behind
        Assert.Equal(["RL-14", "X-02"], b.Tasks); // its own three commits; D-9 is a main commit further down
        Assert.Equal(["# HANDOFF", "Next: eval vs. SITL baseline"], b.Handoff);
        Assert.Null(sim.Branches[1].Handoff); // its "Could not resolve file" error is not a repository error
        Assert.Empty(repos.Single(r => r.Repo == "DevResearching/nav").Branches);
        Assert.Equal(3, rate!.Cost);
    }

    [Fact]
    public void ARepositoryWhoseBranchesFailedSaysSo()
    {
        var picks = Picks();
        var alias = "d" + SimIndex(picks);
        var json = Data(new JsonObject { [alias] = null }, new JsonArray(new JsonObject
        {
            ["path"] = new JsonArray(alias),
            ["message"] = "Something went wrong while executing your query.",
        }));
        Assert.Equal("Something went wrong while executing your query.", WorkTracksQuery.ParseDetails(json, picks).Repos[SimIndex(picks)].Error);
    }

    [Fact]
    public void WithoutDetailsEveryPickStillShows()
    {
        var (repos, rate, _) = WorkTracksQuery.ParseDetails(null, Picks());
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
    [InlineData("Field 'associatedPullRequests' doesn't exist on type 'Ref'", "pr")]
    [InlineData("Field 'statusCheckRollup' doesn't exist on type 'Commit'", "pr")]
    [InlineData("Field 'reviewDecision' doesn't exist on type 'PullRequest'", "pr")]
    [InlineData("Field 'isDraft' doesn't exist on type 'PullRequest'", "pr")]
    [InlineData("Field 'associatedPullRequests' doesn't accept argument 'orderBy'", "pr")]
    [InlineData("Field 'associatedPullRequests' doesn't accept argument 'states'", "pr")]
    [InlineData("Field 'prOpen' doesn't accept argument 'states'", "pr")] // GitHub names the alias, not the field
    [InlineData("Field 'prLast' doesn't accept argument 'orderBy'", "pr")]
    [InlineData("Argument 'states' on Field 'prOpen' has an invalid value (OPEN). Expected type '[PullRequestState!]'.", "pr")]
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
        Assert.Matches(@"d\d+: repository", queries[1]);
        var snap = monitor.Raw!;
        Assert.Null(snap.Error);
        Assert.Equal(("Kanan99", 30), (snap.Viewer, snap.Days));
        // the listed repositories first, then the active unlisted one
        Assert.Equal(["DevResearching/nav", "Kanan99/gone", "Kanan99/sim"], snap.Repos.Select(r => r.Repo));
        Assert.Equal("Could not resolve to a Repository with the name 'Kanan99/gone'.", snap.Repos[1].Error);
        Assert.Equal(2, snap.Repos[2].Branches.Count);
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
                : new WorkTracksMonitor.GhAnswer(0, DetailsAnswer(SimAlias(args[3])), ""));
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
        Assert.Equal(2, monitor.Raw.Repos.Single(r => r.Repo == "Kanan99/sim").Branches.Count);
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
        Assert.Equal("select", options["otherRepos"]);
        Assert.False(options.ContainsKey("other")); // the old boolean: still read from saved widgets, no longer offered
        Assert.Equal("bool", options["handoff"]);
        Assert.Equal("bool", options["showClosed"]);
        Assert.Equal("text", options["taskPrefixes"]);
        Assert.Equal("bool", options["collaborators"]);
        var prefixes = entry["options"]!.AsArray().Single(o => (string?)o!["key"] == "taskPrefixes")!;
        Assert.Equal(string.Join(",", WorkTracks.DefaultTaskPrefixes), (string?)prefixes["default"]);
    }

    // ---------------------------------------------------------------- fixtures

    private (ConfigStore Store, WorkTracksMonitor Monitor) Start(string[] sections, bool widget = true, bool pageEnabled = true,
        bool handoff = true, object? other = null, int? days = null, string? otherRepos = "default", string? only = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<WorkTracksMonitor.GhAnswer>>? gh = null,
        bool alerts = true, bool alertNight = false, PushStore? push = null, string? taskPrefixes = null, bool? collaborators = null)
    {
        var options = new Dictionary<string, object> { ["sections"] = sections, ["handoff"] = handoff, ["other"] = other ?? true,
            ["alerts"] = alerts, ["alertNight"] = alertNight };
        if (days is { } d) options["days"] = d;
        if (taskPrefixes is not null) options["taskPrefixes"] = taskPrefixes;
        // "default": the tests written when Other was a plain switch: on unless other: false; null leaves the key out (as
        // saved before it existed)
        if (otherRepos == "default") otherRepos = other is false ? "off" : "on";
        if (otherRepos is not null) options["otherRepos"] = otherRepos;
        if (only is not null) options["only"] = only;
        if (collaborators is { } col) options["collaborators"] = col;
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
        return (store, new WorkTracksMonitor(store, NullLogger<WorkTracksMonitor>.Instance, gh, _time, push));
    }

    /// <summary>gh answering the discovery request with <see cref="DiscoveryAnswer"/> and the details one with <see cref="DetailsAnswer"/>.</summary>
    private static Func<IReadOnlyList<string>, CancellationToken, Task<WorkTracksMonitor.GhAnswer>> Gh(List<string> queries) => (args, _) =>
    {
        queries.Add(args[3]);
        var discovery = args[3].Contains("viewer");
        return Task.FromResult(new WorkTracksMonitor.GhAnswer(1, discovery ? DiscoveryAnswer() : DetailsAnswer(SimAlias(args[3])), ""));
    };

    private static string Data(JsonObject data, JsonArray? errors = null)
    {
        var root = new JsonObject { ["data"] = data };
        if (errors is not null) root["errors"] = errors;
        return root.ToJsonString();
    }

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:ssZ");

    private static JsonObject Repo(string name, DateTimeOffset pushed, string main = "main", (string Name, DateTimeOffset At)[]? branches = null,
        int? total = null, bool archived = false, string? cursor = null) => new()
        {
            ["nameWithOwner"] = name,
            ["pushedAt"] = Iso(pushed),
            ["isArchived"] = archived,
            ["defaultBranchRef"] = new JsonObject { ["name"] = main },
            ["refs"] = new JsonObject
            {
                ["totalCount"] = total ?? (branches?.Length ?? 0),
                ["pageInfo"] = new JsonObject { ["hasNextPage"] = cursor is not null || (total ?? 0) > (branches?.Length ?? 0), ["endCursor"] = cursor },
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
        string? handoff = null, string? message = null) => new()
        {
            ["compare"] = aheadBy is null ? null : new JsonObject { ["aheadBy"] = aheadBy, ["behindBy"] = behindBy },
            ["target"] = new JsonObject
            {
                ["committedDate"] = Iso(at),
                ["messageHeadline"] = subject,
                ["message"] = message ?? subject,
                ["history"] = new JsonObject { ["nodes"] = new JsonArray((history ?? [subject]).Select(s => (JsonNode)new JsonObject { ["messageHeadline"] = s }).ToArray()) },
                ["handoff"] = handoff is null ? null : new JsonObject { ["object"] = new JsonObject { ["text"] = handoff, ["isBinary"] = false } },
            },
        };

    /// <summary>A branch's pull request alias (pK): its latest open pull request, its latest of any state, its tip's CI.</summary>
    private static JsonObject PrRef(JsonObject? open = null, JsonObject? last = null, string? ci = null) => new()
    {
        ["prOpen"] = new JsonObject { ["nodes"] = open is null ? new JsonArray() : new JsonArray(open) },
        ["prLast"] = new JsonObject { ["nodes"] = last is null ? new JsonArray() : new JsonArray(last) },
        ["target"] = new JsonObject { ["statusCheckRollup"] = ci is null ? null : new JsonObject { ["state"] = ci } },
    };

    private static JsonObject PrNode(int number = 42, string state = "OPEN", bool draft = false, string? review = "APPROVED",
        string repo = "Kanan99/sim") => new()
        {
            ["number"] = number,
            ["state"] = state,
            ["isDraft"] = draft,
            ["reviewDecision"] = review,
            ["repository"] = new JsonObject { ["nameWithOwner"] = repo },
        };

    /// <summary>The alias the details request gives sim (the only picked repository with branches in these fixtures).</summary>
    private static string SimAlias(string query) => System.Text.RegularExpressions.Regex.Match(query, @"(d\d+): repository").Groups[1].Value;

    private static int SimIndex(List<WorkTracksQuery.Pick> picks) => picks.FindIndex(p => p.Repo.Repo == "Kanan99/sim");

    /// <summary>The details of sim's picked branches: claude/new deleted meanwhile (null), feat/RL-14, fix/DEP-03 without HANDOFF.md.</summary>
    private static string DetailsAnswer(string alias = "d0", string b1State = "blocked", string? b2State = null) => Data(new JsonObject
    {
        ["rateLimit"] = new JsonObject { ["limit"] = 5000, ["cost"] = 3, ["remaining"] = 4987, ["resetAt"] = "2026-12-02T12:40:00Z" },
        [alias] = new JsonObject
        {
            ["b0"] = null,
            ["b1"] = Detail(Now.AddHours(-3), "RL-14: curriculum stages", aheadBy: 1, behindBy: 3,
                message: "RL-14: curriculum stages\n\ninternal note: GPU box credentials rotated\n\nClaude-Session: https://claude.ai/code/session_017tjsPvg9zgpayqUjXXYrgc",
                history: ["RL-14: curriculum stages", "X-02 bump obs schema", "wip", "D-9 on main"],
                handoff: $"<!-- track: state={b1State}; waiting=Proceed on plan step 3; decisions=1 -->\n# HANDOFF\n\nNext: eval vs. SITL baseline\n"),
            ["p1"] = PrRef(PrNode(), PrNode(), "SUCCESS"),
            ["p2"] = PrRef(),
            ["b2"] = Detail(Now.AddDays(-5), "DEP-03 retry param fetch", aheadBy: 6, behindBy: 2,
                handoff: b2State is null ? null : $"<!-- track: state={b2State}; waiting=Which retry limit? -->\nretry"),
        },
    }, new JsonArray(new JsonObject
    {
        ["type"] = "NOT_FOUND",
        ["path"] = new JsonArray(alias, "b2", "target", "handoff"),
        ["message"] = "Could not resolve file for path 'HANDOFF.md'.",
    }));

    /// <summary>An exception type no code in the agent catches by name.</summary>
    private sealed class StackOverflowGuardException(string message) : Exception(message);

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        /// <summary>The next GetUtcNow throws (an unexpected error inside a poll).</summary>
        public bool ThrowNext { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            if (!ThrowNext) return Now;
            ThrowNext = false;
            throw new StackOverflowGuardException("boom");
        }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc; // the "computer's clock" of the night-time tests
    }
}
