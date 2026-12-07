using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Sentry's state, log and photos on the agent (no HTTP here: see SentryGateTests). The clock is the test's, so cooldowns,
/// rate limits and the rule window are exact; the folder is a temporary one.
/// </summary>
public sealed class SentryServiceTests : IDisposable
{
    private const string Phone = "phoneA1", Other = "phoneB2";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-sentry-" + Guid.NewGuid().ToString("N"));
    private readonly string _config;
    private readonly ConfigStore _store;
    private readonly PushStore _push;
    private long _now = 1_800_000_000_000;
    private DateTime _local = new(2026, 6, 1, 12, 0, 0);
    private int _stamp;

    public SentryServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _config = Path.Combine(_dir, "config.json");
        WriteConfig();
        _store = new ConfigStore(_config);
        _push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "data.json"));
    }

    public void Dispose()
    {
        _push.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    internal static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 0xFF, 0xD9];

    private void WriteConfig(string sentry = "\"enabled\":true", string extra = "")
    {
        File.WriteAllText(_config, "{\"sentry\":{" + sentry + "},\"phones\":[{\"id\":\"" + Phone + "\",\"name\":\"Hall phone\"}]" + extra + "}");
        File.SetLastWriteTimeUtc(_config, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++_stamp));
    }

    private SentryService New(ListLogger<SentryService>? log = null) =>
        new(_store, _push, log ?? new ListLogger<SentryService>(), Path.Combine(_dir, "sentry"), () => _now, () => _local);

    private List<PanelEvent> Events(string kind, long since) => _push.Since(since).Where(e => e.Kind == kind).ToList();

    // ---------------------------------------------------------------- settings

    [Fact]
    public void TheSettingsAreKeptInRange()
    {
        var c = SentryConfig.Normalized(new SentryConfig { Sensitivity = 500, CooldownSec = 1, KeepEvents = 5000, KeepSnapshots = 0, Mqtt = null! });
        Assert.Equal(100, c.Sensitivity);
        Assert.Equal(5, c.CooldownSec);
        Assert.Equal(1000, c.KeepEvents);
        Assert.Equal(SentryConfig.DefaultKeepSnapshots, c.KeepSnapshots); // an empty field is the default, not the smallest
        Assert.Equal(SentryMqttConfig.DefaultPrefix, c.Mqtt.TopicPrefix);
        c = SentryConfig.Normalized(new SentryConfig { Sensitivity = 0, CooldownSec = 99999, KeepEvents = 3, KeepSnapshots = 500 });
        Assert.Equal(SentryConfig.DefaultSensitivity, c.Sensitivity);
        Assert.Equal(3600, c.CooldownSec);
        Assert.Equal(10, c.KeepEvents);
        Assert.Equal(100, c.KeepSnapshots);
        Assert.False(new SentryConfig().Enabled); // off until Settings turns it on
        Assert.False(new SentryConfig().Mqtt.Publish);
        Assert.False(new SentryConfig().Mqtt.Commands);
    }

    [Theory]
    [InlineData(" home/cams/ ", "home/cams")]
    [InlineData("/a/b/", "a/b")]
    [InlineData("a/+/b", SentryMqttConfig.DefaultPrefix)]
    [InlineData("a/#", SentryMqttConfig.DefaultPrefix)]
    [InlineData("$SYS/x", SentryMqttConfig.DefaultPrefix)]
    [InlineData("a//b", SentryMqttConfig.DefaultPrefix)]
    [InlineData("a/b\nc", SentryMqttConfig.DefaultPrefix)]
    [InlineData("", SentryMqttConfig.DefaultPrefix)]
    [InlineData(null, SentryMqttConfig.DefaultPrefix)]
    public void ThePrefixIsAPlainTopic(string? given, string expected) => Assert.Equal(expected, SentryMqttConfig.CleanPrefix(given));

    [Fact]
    public void APrefixTooLongForTheLongestTopicFallsBack()
    {
        Assert.Equal(SentryMqttConfig.DefaultPrefix, SentryMqttConfig.CleanPrefix(new string('p', SentryMqttConfig.MaxPrefix + 1)));
        var longest = new string('p', SentryMqttConfig.MaxPrefix);
        Assert.Equal(longest, SentryMqttConfig.CleanPrefix(longest));
        // even then the longest topic stays within the limit
        Assert.NotNull(SentryMqtt.Topic(longest, new string('d', 32), SentryMqtt.Snapshot));
    }

    [Fact]
    public void TheSettingsFileIsNormalisedWhenRead()
    {
        WriteConfig("\"enabled\":true,\"sensitivity\":-4,\"keepSnapshots\":1000,\"mqtt\":{\"topicPrefix\":\"x/#\",\"publish\":true}");
        var s = _store.Get().Sentry;
        Assert.True(s.Enabled);
        Assert.Equal(SentryConfig.DefaultSensitivity, s.Sensitivity);
        Assert.Equal(100, s.KeepSnapshots);
        Assert.Equal(SentryMqttConfig.DefaultPrefix, s.Mqtt.TopicPrefix);
        Assert.True(s.Mqtt.Publish);
        Assert.Contains("sentry-motion", RuleConfig.Triggers);
        Assert.Contains("sentry-tamper", RuleConfig.Triggers);
    }

    // ---------------------------------------------------------------- state

    [Fact]
    public void APhoneJoinsWithItsFirstPollOnlyWhileSentryIsOn()
    {
        WriteConfig("\"enabled\":false");
        var sentry = New();
        var state = sentry.State(Phone, "Pixel");
        Assert.False(state.Enabled);
        Assert.False(state.Armed);
        Assert.Empty(sentry.Status());
        Assert.False(Directory.Exists(Path.Combine(_dir, "sentry"))); // nothing is kept while it is off

        WriteConfig("\"enabled\":true,\"sensitivity\":70,\"cooldownSec\":12,\"snapshotOnMotion\":false,\"tamperAlert\":false");
        state = sentry.State(Phone, "Pixel");
        Assert.Equal(new SentryState(true, false, 70, 12, false, false, "front", null), state);
        WriteConfig("\"enabled\":true,\"camera\":\"BACK\"");
        Assert.Equal("back", sentry.State(Phone, null).Camera);
        WriteConfig("\"enabled\":true,\"camera\":\"side\"");
        Assert.Equal("front", sentry.State(Phone, null).Camera);
        Assert.Single(sentry.Status());
    }

    [Fact]
    public void ArmingReachesThePhoneThroughThePushChannelAndItsPoll()
    {
        var sentry = New();
        sentry.State(Phone, "Pixel");
        var seq = _push.Seq;
        var (devices, status, error) = sentry.Command(SentryService.Arm, Phone, addUnknown: false, "test");
        Assert.Null(error);
        Assert.Equal(200, status);
        Assert.Equal([Phone], devices);
        var e = Assert.Single(Events("sentry", seq)).Data!.Value;
        Assert.Equal(Phone, e.GetProperty("device").GetString());
        Assert.True(e.GetProperty("armed").GetBoolean());
        Assert.True(sentry.State(Phone, null).Armed);

        // arming again changes nothing and says nothing
        seq = _push.Seq;
        sentry.Command(SentryService.Arm, Phone, addUnknown: false, "test");
        Assert.Empty(Events("sentry", seq));

        // the photo request carries an id the phone answers with
        sentry.Command(SentryService.TakeSnapshot, Phone, addUnknown: false, "test");
        var request = sentry.State(Phone, null).SnapshotRequest;
        Assert.Matches("^[0-9a-f]{12}$", request);
        Assert.Equal(request, Events("sentry", seq).Last().Data!.Value.GetProperty("snapshotRequest").GetString());
        // an unanswered request does not wait for ever
        _now += SentryService.SnapshotRequestMs + 1;
        Assert.Null(sentry.State(Phone, null).SnapshotRequest);
    }

    [Fact]
    public void CommandsWithoutADeviceReachEveryPhoneThatRunsSentry()
    {
        var sentry = New();
        Assert.Equal(404, sentry.Command(SentryService.Arm, null, addUnknown: true, "test").Status); // none yet
        sentry.State(Phone, null);
        sentry.State(Other, null);
        Assert.Equal([Phone, Other], sentry.Command(SentryService.Arm, null, addUnknown: true, "test").Devices.Order());
        Assert.All(sentry.Status(), s => Assert.True(Json(s).GetProperty("armed").GetBoolean()));
        Assert.Equal(404, sentry.Command(SentryService.Arm, "unknown9", addUnknown: false, "test").Status);
        Assert.Equal(400, sentry.Command("explode", Phone, addUnknown: true, "test").Status);
        WriteConfig("\"enabled\":false");
        Assert.Equal(403, sentry.Command(SentryService.Disarm, Phone, addUnknown: true, "test").Status);
    }

    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);

    // ---------------------------------------------------------------- events

    [Fact]
    public void MotionCountsOnlyWhileArmedAndNotWithinTheCooldown()
    {
        WriteConfig("\"enabled\":true,\"cooldownSec\":30");
        var sentry = New();
        Assert.Equal(SentryResult.Ignored, sentry.Record(Phone, null, "motion", 1, 0.2, null)); // not armed
        sentry.Command(SentryService.Arm, Phone, addUnknown: true, "test");
        var seq = _push.Seq;
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "motion", 1, 0.2, null));
        _now += 10_000;
        Assert.Equal(SentryResult.Ignored, sentry.Record(Phone, null, "motion", 2, 0.3, null));
        _now += 21_000;
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "motion", 3, 0.4, null));
        Assert.Equal(2, sentry.Events(Phone, 50).Count(e => e.Type == "motion"));
        var notes = Events("notify", seq);
        Assert.Equal(2, notes.Count);
        var n = notes[0].Data!.Value;
        Assert.Equal("Sentry", n.GetProperty("title").GetString());
        Assert.Equal("Motion at Hall phone", n.GetProperty("text").GetString()); // the name Settings › Phones gives it
        Assert.Equal("warn", n.GetProperty("level").GetString());
        Assert.True(n.GetProperty("wake").GetBoolean());
    }

    [Fact]
    public void TamperFollowsItsSwitchAndIsAnError()
    {
        var sentry = New();
        sentry.Command(SentryService.Arm, Phone, addUnknown: true, "test");
        var seq = _push.Seq;
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "tamper", 1, null, "moved"));
        Assert.Equal("error", Assert.Single(Events("notify", seq)).Data!.Value.GetProperty("level").GetString());
        WriteConfig("\"enabled\":true,\"tamperAlert\":false");
        _now += 600_000;
        Assert.Equal(SentryResult.Ignored, sentry.Record(Phone, null, "tamper", 2, null, null));
    }

    [Fact]
    public void TheNotificationRespectsItsSwitchAndTheNightScreen()
    {
        WriteConfig("\"enabled\":true,\"notifyPhone\":false");
        var sentry = New();
        sentry.Command(SentryService.Arm, Phone, addUnknown: true, "test");
        var seq = _push.Seq;
        sentry.Record(Phone, null, "motion", 1, 0.5, null);
        Assert.Empty(Events("notify", seq));

        // the banner still comes at night, without waking the screen
        WriteConfig("\"enabled\":true", ",\"night\":{\"enabled\":true,\"start\":\"23:00\",\"end\":\"06:00\"}");
        _local = new DateTime(2026, 6, 1, 2, 30, 0);
        _now += 600_000;
        sentry.Record(Phone, null, "motion", 2, 0.5, null);
        Assert.False(Assert.Single(Events("notify", seq)).Data!.Value.GetProperty("wake").GetBoolean());
    }

    [Fact]
    public void ThePhoneArmingItselfIsBelievedAndAnnounced()
    {
        var sentry = New();
        var seq = _push.Seq;
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, "Pixel 8", "armed", 5, null, null));
        Assert.True(sentry.State(Phone, null).Armed);
        Assert.True(Assert.Single(Events("sentry", seq)).Data!.Value.GetProperty("armed").GetBoolean());
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "disarmed", 6, null, "camera busy"));
        Assert.False(sentry.State(Phone, null).Armed);
        Assert.Equal("camera busy", sentry.Events(Phone, 1).Single().Detail);

        // Sentry turned off on the computer: the phone stops and says so, and is not armed again when it comes back on
        sentry.Record(Phone, null, "armed", 7, null, "camera: front");
        WriteConfig("\"enabled\":false");
        Assert.Equal(SentryResult.Off, sentry.Record(Phone, null, "motion", 8, 0.5, null));
        Assert.Equal(SentryResult.Off, sentry.Record(Other, null, "disarmed", 8, null, null)); // nothing kept for a new phone
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "disarmed", 8, null, "Sentry is off on the computer"));
        WriteConfig();
        Assert.False(sentry.State(Phone, null).Armed);
        Assert.DoesNotContain(sentry.Status(), x => Json(x).GetProperty("device").GetString() == Other);
    }

    [Fact]
    public void ADisarmMadeOnThePhoneWhileTheComputerWasAwayUndoesTheArmBeforeIt()
    {
        var sentry = New();
        var armedAt = _now;
        sentry.Command(SentryService.Arm, Phone, addUnknown: true, "test");
        // disarmed on the phone five minutes later, out of reach; the event arrives when the computer is back
        _now += 20 * 60_000;
        var seq = _push.Seq;
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "disarmed", armedAt + 5 * 60_000, null, "disarmed on the phone"));
        Assert.False(sentry.State(Phone, null).Armed);
        Assert.False(Assert.Single(Events("sentry", seq)).Data!.Value.GetProperty("armed").GetBoolean());
    }

    [Fact]
    public void ALateReportDoesNotUndoACommandSentAfterIt()
    {
        var sentry = New();
        sentry.State(Phone, null);
        var phoneDisarmedAt = _now;
        _now += 5 * 60_000;
        sentry.Command(SentryService.Arm, Phone, addUnknown: false, "test"); // armed on the computer after the phone's disarm
        _now += 5 * 60_000;
        Assert.Equal(SentryResult.Ignored, sentry.Record(Phone, null, "disarmed", phoneDisarmedAt, null, "disarmed on the phone"));
        Assert.True(sentry.State(Phone, null).Armed);
        // the same for an old "armed" against a later disarm
        sentry.Command(SentryService.Disarm, Phone, addUnknown: false, "test");
        Assert.Equal(SentryResult.Ignored, sentry.Record(Phone, null, "armed", phoneDisarmedAt + 60_000, null, null));
        Assert.False(sentry.State(Phone, null).Armed);

        // a report right after a command is about that command, even from a phone whose clock is a few seconds behind
        sentry.Command(SentryService.Arm, Phone, addUnknown: false, "test");
        _now += 1000;
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "disarmed", _now - 6000, null, "camera permission refused"));
        Assert.False(sentry.State(Phone, null).Armed);
    }

    [Fact]
    public void QueuedAlertsAreJudgedByThePhonesClock()
    {
        WriteConfig("\"enabled\":true,\"cooldownSec\":30");
        var sentry = New();
        sentry.Command(SentryService.Arm, Phone, addUnknown: true, "test");
        // three alerts a minute apart, queued while the computer was away, arrive in one burst
        var t = _now - 5 * 60_000;
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "motion", t, 0.2, null));
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "motion", t + 60_000, 0.2, null));
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "motion", t + 120_000, 0.2, null));
        Assert.Equal(SentryResult.Ignored, sentry.Record(Phone, null, "motion", t + 130_000, 0.2, null)); // within the cooldown
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "tamper", t + 10_000, 2, null)); // tamper has its own
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "tamper", t + 50_000, 2, null));
        Assert.Equal(3, sentry.Events(Phone, 50).Count(e => e.Type == "motion"));
        Assert.Equal(t + 120_000, sentry.Events(Phone, 50).First(e => e.Type == "motion").At);

        // a clock too far ahead is not believed: the agent's own decides, so it cannot open the cooldown early
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "motion", _now, 0.2, null));
        Assert.Equal(SentryResult.Ignored, sentry.Record(Phone, null, "motion", _now + 3600_000, 0.2, null));
        Assert.Equal(_now, SentryService.EventTime(_now + SentryService.PhoneAheadMs + 1, _now));
        Assert.Equal(_now - 1000, SentryService.EventTime(_now - 1000, _now));
        Assert.Equal(_now, SentryService.EventTime(_now - SentryService.PhoneBehindMs - 1, _now));
        // the phone's clock set back an hour: the agent's clock keeps alerts going instead of silencing them for that hour
        _now += 31_000;
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "motion", t - 3600_000, 0.2, null));
    }

    [Fact]
    public void SensorReadingsDoNotUseUpTheAlertsShare()
    {
        var sentry = New();
        sentry.Command(SentryService.Arm, Phone, addUnknown: true, "test");
        for (var i = 0; i < SentryService.SensorsPerMinute; i++) Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "proximity", i + 1, i % 2, null));
        Assert.Equal(SentryResult.TooMany, sentry.Record(Phone, null, "proximity", 99, 1, null));
        Assert.Equal(SentryResult.TooMany, sentry.Record(Phone, null, "light", 99, 12, null));
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "motion", 100, 0.5, null));
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "disarmed", 101, null, null));
    }

    [Fact]
    public void APhoneIsOnlineWhileAnyOfItsRequestsArrive()
    {
        long panelRequest = 0;
        var sentry = new SentryService(_store, _push, new ListLogger<SentryService>(), Path.Combine(_dir, "sentry"), () => _now, () => _local,
            id => id == Phone ? panelRequest : 0);
        sentry.State(Phone, null);
        _now += SentryService.OfflineAfterMs;
        Assert.False(Json(Assert.Single(sentry.Status())).GetProperty("online").GetBoolean());
        Assert.Equal("offline", Assert.Single(sentry.MqttView()).State);
        // disarmed, its service polls nothing, but its panel still talks to the computer
        panelRequest = _now - 5000;
        var s = Json(Assert.Single(sentry.Status()));
        Assert.True(s.GetProperty("online").GetBoolean());
        Assert.Equal(panelRequest, s.GetProperty("lastSeen").GetInt64());
        Assert.Equal("disarmed", Assert.Single(sentry.MqttView()).State);
    }

    [Fact]
    public void SensorReadingsUpdateValuesWithoutFillingTheLog()
    {
        var sentry = New();
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "battery", 1, 87, null));
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "light", 1, 12.5, null));
        Assert.Equal(SentryResult.Invalid, sentry.Record(Phone, null, "light", 1, null, null)); // a reading needs its value
        Assert.Empty(sentry.Events(Phone, 50));
        var s = Json(Assert.Single(sentry.Status()));
        Assert.Equal(87, s.GetProperty("battery").GetDouble());
        Assert.Equal(12.5, s.GetProperty("light").GetDouble());
        Assert.Equal(SentryResult.Invalid, sentry.Record(Phone, null, "explode", 1, null, null));
    }

    [Fact]
    public void DetailIsCutAndCleaned()
    {
        var sentry = New();
        sentry.Record(Phone, null, "error", 1, null, "line1\nline2\u0007" + new string('x', 500));
        var detail = sentry.Events(Phone, 1).Single().Detail!;
        Assert.Equal(SentryService.MaxDetail, detail.Length);
        Assert.StartsWith("line1line2x", detail);
        Assert.Null(SentryService.CleanDetail(" \n "));
        // a cut never leaves half of a surrogate pair
        Assert.False(char.IsHighSurrogate(SentryService.CleanDetail(new string('a', 199) + "😀")![^1]));
    }

    [Fact]
    public void APhoneThatSendsTooMuchIsSlowedDown()
    {
        var sentry = New();
        for (var i = 0; i < SentryService.EventsPerMinute; i++) Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "error", i + 1, null, null));
        Assert.Equal(SentryResult.TooMany, sentry.Record(Phone, null, "error", 99, null, null));
        Assert.Equal(SentryResult.Ok, sentry.Record(Other, null, "error", 1, null, null)); // another phone has its own share
        _now += 60_000;
        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "error", 100, null, null));
    }

    [Fact]
    public void TheLogIsBoundedAndSurvivesARestartInAnOwnerOnlyFile()
    {
        WriteConfig("\"enabled\":true,\"keepEvents\":10");
        var sentry = New();
        sentry.Command(SentryService.Arm, Phone, addUnknown: true, "test");
        for (var i = 1; i <= 25; i++)
        {
            _now += 1000;
            if (i % 20 == 0) _now += 60_000; // past the rate limit
            sentry.Record(Phone, "Pixel", "error", i, i, "e" + i);
        }
        var events = sentry.Events(Phone, 1000);
        Assert.Equal(10, events.Count);
        Assert.Equal("e25", events[0].Detail); // newest first
        Assert.Equal("e16", events[^1].Detail);

        var folder = Path.Combine(_dir, "sentry", SentryService.FolderOf(Phone));
        var file = Path.Combine(folder, "state.json");
        Assert.True(File.Exists(file));
        Assert.DoesNotContain(Phone, Path.GetFileName(folder)); // no folder name made from what a phone sent
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(_dir, "sentry")));
        }

        var again = New();
        Assert.Equal(events.Select(e => e.Detail), again.Events(Phone, 1000).Select(e => e.Detail));
        Assert.True(again.State(Phone, null).Armed); // armed stays armed across a restart of the computer
        var status = Json(Assert.Single(again.Status()));
        Assert.Equal("Pixel", status.GetProperty("model").GetString());

        // a folder that does not belong to the id inside is not taken for that phone
        var stray = Path.Combine(_dir, "sentry", "0123456789abcdef");
        Directory.CreateDirectory(stray);
        File.Copy(file, Path.Combine(stray, "state.json"));
        Assert.Single(New().Status());
    }

    [Fact]
    public void ADamagedFileStartsThatPhoneEmpty()
    {
        var sentry = New();
        sentry.Record(Phone, null, "error", 1, null, null);
        File.WriteAllText(Path.Combine(_dir, "sentry", SentryService.FolderOf(Phone), "state.json"), "{ not json");
        var log = new ListLogger<SentryService>();
        Assert.Empty(New(log).Status());
        Assert.Contains(log.Lines, l => l.Contains("could not read"));
    }

    // ---------------------------------------------------------------- photos

    [Fact]
    public void PhotosRotateAndAnswerTheirRequest()
    {
        WriteConfig("\"enabled\":true,\"keepSnapshots\":3");
        var sentry = New();
        sentry.Command(SentryService.TakeSnapshot, Phone, addUnknown: true, "test");
        var request = sentry.State(Phone, null).SnapshotRequest!;
        var seq = _push.Seq;
        // a photo with another id leaves the request open
        Assert.Equal(SentryResult.Ok, sentry.StoreSnapshot(Phone, null, "request", "nope", Jpeg));
        Assert.Equal(request, sentry.State(Phone, null).SnapshotRequest);
        Assert.Equal(SentryResult.Ok, sentry.StoreSnapshot(Phone, null, "request", request, Jpeg));
        Assert.Null(sentry.State(Phone, null).SnapshotRequest);
        Assert.NotEmpty(Events("sentry", seq));

        for (var i = 0; i < 4; i++) { _now += 1000; Assert.Equal(SentryResult.Ok, sentry.StoreSnapshot(Phone, null, "motion", null, [.. Jpeg, (byte)i])); }
        var folder = Path.Combine(_dir, "sentry", SentryService.FolderOf(Phone));
        var files = Directory.GetFiles(folder, "*.jpg");
        Assert.Equal(3, files.Length);
        Assert.All(files, f => Assert.Matches(@"^\d{13}-(motion|request|tamper)\.jpg$", Path.GetFileName(f)));
        if (!OperatingSystem.IsWindows())
            foreach (var f in files) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(f));
        Assert.Equal(3, sentry.Snapshot(Phone, 0)!.Jpeg[^1]); // the latest
        Assert.Equal(1, sentry.Snapshot(Phone, 2)!.Jpeg[^1]);
        Assert.Null(sentry.Snapshot(Phone, 3));
        Assert.Equal(3, Json(Assert.Single(sentry.Status())).GetProperty("snapshotCount").GetInt32());

        // the photos are found again after a restart, and a lower limit applies to them
        WriteConfig("\"enabled\":true,\"keepSnapshots\":1");
        var again = New();
        Assert.Equal(3, again.Snapshot(null, 0)!.Jpeg[^1]);
        Assert.Single(Directory.GetFiles(folder, "*.jpg"));
    }

    [Fact]
    public void LoweredLimitsApplyAtOnce()
    {
        WriteConfig("\"enabled\":true,\"keepSnapshots\":5,\"keepEvents\":50");
        var sentry = New();
        for (var i = 0; i < 5; i++) { _now += 1000; sentry.StoreSnapshot(Phone, null, "motion", null, [.. Jpeg, (byte)i]); }
        for (var i = 0; i < 20; i++) sentry.Record(Phone, null, "error", i + 1, null, "e" + i);
        var folder = Path.Combine(_dir, "sentry", SentryService.FolderOf(Phone));
        Assert.Equal(5, Directory.GetFiles(folder, "*.jpg").Length);

        // saved in Settings: the extra photos leave the disk then, not at the phone's next photo
        WriteConfig("\"enabled\":true,\"keepSnapshots\":2,\"keepEvents\":10");
        sentry.ApplyLimits();
        Assert.Equal(2, Directory.GetFiles(folder, "*.jpg").Length);
        Assert.Equal(4, sentry.Snapshot(Phone, 0)!.Jpeg[^1]);
        Assert.Null(sentry.Snapshot(Phone, 2));
        Assert.Equal(10, sentry.Events(Phone, 1000).Count);
        Assert.Equal(2, Json(Assert.Single(sentry.Status())).GetProperty("snapshotCount").GetInt32());
        // and the file was written so
        Assert.Equal(10, JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "state.json"))).RootElement.GetProperty("events").GetArrayLength());

        // edited by hand in the file: the next read applies it
        WriteConfig("\"enabled\":true,\"keepSnapshots\":1,\"keepEvents\":10");
        Assert.Equal(1, Json(Assert.Single(sentry.Status())).GetProperty("snapshotCount").GetInt32());
        Assert.Single(Directory.GetFiles(folder, "*.jpg"));
    }

    [Fact]
    public void OnlyJpegsAreStored()
    {
        var sentry = New();
        Assert.Equal(SentryResult.Invalid, sentry.StoreSnapshot(Phone, null, "motion", null, Encoding.ASCII.GetBytes("<svg></svg>")));
        Assert.Equal(SentryResult.Invalid, sentry.StoreSnapshot(Phone, null, "motion", null, [0xFF, 0xD8]));
        Assert.Equal(SentryResult.Invalid, sentry.StoreSnapshot(Phone, null, "../../x", null, Jpeg));
        Assert.Equal(SentryResult.Invalid, sentry.StoreSnapshot(Phone, null, "motion", null, new byte[SentryService.MaxSnapshotBytes + 1]));
        var big = new byte[SentryService.MaxSnapshotBytes];
        Jpeg.CopyTo(big, 0);
        Assert.Equal(SentryResult.Ok, sentry.StoreSnapshot(Phone, null, "motion", null, big));
        WriteConfig("\"enabled\":false");
        Assert.Equal(SentryResult.Off, sentry.StoreSnapshot(Phone, null, "motion", null, Jpeg));
    }

    [Fact]
    public void PhotosAreRateLimitedPerPhone()
    {
        var sentry = New();
        for (var i = 0; i < SentryService.SnapshotsPerMinute; i++) Assert.Equal(SentryResult.Ok, sentry.StoreSnapshot(Phone, null, "motion", null, Jpeg));
        Assert.Equal(SentryResult.TooMany, sentry.StoreSnapshot(Phone, null, "motion", null, Jpeg));
    }

    [Fact]
    public void ForgettingAPhoneDeletesItsLogAndPhotos()
    {
        var sentry = New();
        sentry.StoreSnapshot(Phone, null, "motion", null, Jpeg);
        var folder = Path.Combine(_dir, "sentry", SentryService.FolderOf(Phone));
        Assert.True(Directory.Exists(folder));
        var forgotten = new List<string>();
        sentry.Forgotten += forgotten.Add;
        Assert.True(sentry.Forget(Phone));
        Assert.Equal([Phone], forgotten); // MQTT empties its retained topics
        Assert.False(Directory.Exists(folder));
        Assert.Empty(sentry.Status());
        Assert.False(sentry.Forget(Phone));
    }

    [Fact]
    public void TheNumberOfPhonesIsBounded()
    {
        var sentry = New();
        for (var i = 0; i < SentryService.MaxDevices; i++) sentry.State("p" + i, null);
        Assert.Equal(SentryService.MaxDevices, sentry.Status().Count);
        Assert.Equal(SentryResult.Full, sentry.Record("pextra", null, "error", 1, null, null));
        Assert.Equal(409, sentry.Command(SentryService.Arm, "pextra", addUnknown: true, "test").Status);
        Assert.False(sentry.State("pextra", null).Armed); // still answered: the phone learns it is not armed
    }

    [Fact]
    public void ALinkedFolderIsNotUsed()
    {
        if (OperatingSystem.IsWindows()) return; // a directory link needs rights there; the check is the same
        var elsewhere = Path.Combine(_dir, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(Path.Combine(_dir, "sentry"), elsewhere);
        var sentry = New();
        Assert.Equal(SentryResult.Failed, sentry.StoreSnapshot(Phone, null, "motion", null, Jpeg));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    // ---------------------------------------------------------------- rules and MQTT commands

    [Fact]
    public void RecentAlertsHoldForAWhileAndMatchByIdOrName()
    {
        var sentry = New();
        sentry.Command(SentryService.Arm, Phone, addUnknown: true, "test");
        Assert.False(sentry.RecentAlert("motion", []).Holds);
        sentry.Record(Phone, null, "motion", 1, 0.5, null);
        Assert.Equal((true, "motion at Hall phone"), sentry.RecentAlert("motion", []));
        Assert.True(sentry.RecentAlert("motion", ["hall"]).Holds);
        Assert.True(sentry.RecentAlert("motion", [Phone.ToUpperInvariant()]).Holds);
        Assert.False(sentry.RecentAlert("motion", ["kitchen"]).Holds);
        Assert.False(sentry.RecentAlert("tamper", []).Holds);
        _now += SentryService.RuleHoldMs;
        Assert.False(sentry.RecentAlert("motion", []).Holds);
    }

    [Fact]
    public void ARuleRunsOnMotion()
    {
        File.WriteAllText(_config, """
            {
              "sentry": { "enabled": true, "notifyPhone": false },
              "rules": [
                { "id": "m", "name": "Intruder", "when": "sentry-motion", "match": "phoneA1", "then": "notify", "text": "{detail}", "whileActive": false },
                { "id": "t", "name": "Moved", "when": "sentry-tamper", "then": "goto", "page": "home", "whileActive": false }
              ]
            }
            """);
        File.SetLastWriteTimeUtc(_config, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        var sentry = New();
        var engine = new RuleEngine(_store, _push,
            new SessionMonitor(NullLogger<SessionMonitor>.Instance), new MediaMonitor(NullLogger<MediaMonitor>.Instance),
            new SystemMonitor(NullLogger<SystemMonitor>.Instance), new PrivacyMonitor(NullLogger<PrivacyMonitor>.Instance),
            new CalendarMonitor(_store, NullLogger<CalendarMonitor>.Instance), new ObsMonitor(_store, NullLogger<ObsMonitor>.Instance),
            new QuotaMonitor(NullLogger<QuotaMonitor>.Instance), new GitHubMonitor(NullLogger<GitHubMonitor>.Instance),
            new BatteryMonitor(NullLogger<BatteryMonitor>.Instance), new PingMonitor(), new AudioControl(), NullLogger<RuleEngine>.Instance, sentry);
        var seq = _push.Seq;
        engine.Evaluate();
        Assert.DoesNotContain(_push.Since(seq), e => e.Kind is "notify" or "goto");

        sentry.Command(SentryService.Arm, Phone, addUnknown: true, "test");
        sentry.Record(Phone, null, "motion", 1, 0.5, null);
        engine.Evaluate();
        Assert.Equal("motion at phoneA1", Assert.Single(Events("notify", seq)).Data!.Value.GetProperty("text").GetString());
        engine.Evaluate(); // once per alert
        Assert.Single(Events("notify", seq));

        sentry.Record(Phone, null, "tamper", 2, null, null);
        engine.Evaluate();
        Assert.Equal("home", Assert.Single(Events("goto", seq)).Data!.Value.GetProperty("page").GetString());
    }

    [Fact]
    public void MqttCommandsAreExactAndOnlyForKnownPhones()
    {
        WriteConfig("\"enabled\":true,\"mqtt\":{\"commands\":false}");
        var sentry = New();
        sentry.State(Phone, null);
        static ReadOnlySequence<byte> P(string s) => new(Encoding.UTF8.GetBytes(s));
        Assert.False(sentry.MqttCommand(Phone, P("arm"))); // commands off
        WriteConfig("\"enabled\":true,\"mqtt\":{\"commands\":true}");
        Assert.False(sentry.MqttCommand("ghost9", P("arm"))); // never ran Sentry
        Assert.False(sentry.MqttCommand(Phone, P("ARM")));
        Assert.False(sentry.MqttCommand(Phone, P("arm now")));
        Assert.False(sentry.MqttCommand(Phone, P(new string(' ', 20) + "arm")));
        Assert.False(sentry.State(Phone, null).Armed);
        Assert.True(sentry.MqttCommand(Phone, P("arm\n")));
        Assert.True(sentry.State(Phone, null).Armed);
        Assert.True(sentry.MqttCommand(Phone, P("snapshot")));
        Assert.NotNull(sentry.State(Phone, null).SnapshotRequest);
        Assert.True(sentry.MqttCommand(Phone, P("disarm")));
        Assert.False(sentry.State(Phone, null).Armed);
        Assert.DoesNotContain(sentry.Status(), s => Json(s).GetProperty("device").GetString() == "ghost9");
    }
}
