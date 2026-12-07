using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Sentry over MQTT, against a broker inside the test process: the topics and payloads it publishes (state retained,
/// events, photos, sensors at most once a minute) and the commands it takes on &lt;prefix&gt;/&lt;device&gt;/cmd.
/// </summary>
public sealed class SentryMqttTests : IAsyncDisposable
{
    private const string Phone = "cam01";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-sentry-mqtt-" + Guid.NewGuid().ToString("N"));
    private readonly List<IAsyncDisposable> _running = [];
    private PushStore? _push;
    private long _now = 1_800_000_000_000;
    private long _mqttNow = 1_800_000_000_000;

    public SentryMqttTests() => Directory.CreateDirectory(_dir);

    public async ValueTask DisposeAsync()
    {
        foreach (var r in Enumerable.Reverse(_running)) await r.DisposeAsync();
        _push?.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Stop(Func<Task> stop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await stop();
    }

    private ConfigStore Store(int port, string sentry)
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, "{\"mqtt\":{\"enabled\":true,\"host\":\"127.0.0.1\",\"port\":" + port + ",\"tls\":false,\"clientId\":\"sentry-test\"},"
            + "\"sentry\":{" + sentry + "}}");
        return new ConfigStore(path);
    }

    /// <summary>New Sentry settings in the same file, written a second later so the store sees the change.</summary>
    private void Rewrite(int port, string sentry)
    {
        var path = Path.Combine(_dir, "config.json");
        var before = File.GetLastWriteTimeUtc(path);
        Store(port, sentry);
        File.SetLastWriteTimeUtc(path, before.AddSeconds(1));
    }

    private async Task<(SentryService Sentry, MqttConnection Mqtt)> Start(MqttTestBroker broker, string sentryJson, bool publisher = true)
    {
        var store = Store(broker.Port, sentryJson);
        _push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "data.json"));
        var sentry = new SentryService(store, _push, NullLogger.Instance, Path.Combine(_dir, "sentry"), () => _now, null);
        var mqtt = new MqttConnection(store, new ListLogger<MqttConnection>(), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(60), _push, sentry);
        await mqtt.StartAsync(CancellationToken.None);
        _running.Add(new Stop(() => mqtt.StopAsync(CancellationToken.None)));
        await Until(() => mqtt.Status.State == MqttConnection.Connected, "the connection");
        if (publisher)
        {
            var pub = new SentryMqtt(store, sentry, mqtt, NullLogger<SentryMqtt>.Instance) { Clock = () => _mqttNow };
            await pub.StartAsync(CancellationToken.None);
            _running.Add(new Stop(() => pub.StopAsync(CancellationToken.None)));
        }
        return (sentry, mqtt);
    }

    private static async Task Until(Func<bool> done, string what, int seconds = 15)
    {
        for (var i = 0; i < seconds * 20; i++)
        {
            if (done()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("timed out waiting for " + what);
    }

    private static List<(string ClientId, string Topic, string Payload, bool Retain, int Qos)> On(MqttTestBroker broker, string topic)
    {
        lock (broker.Published) return broker.Published.Where(p => p.Topic == topic).ToList();
    }

    // ---------------------------------------------------------------- topics

    [Theory]
    [InlineData("cam01", "state", "phonebox/sentry/cam01/state")]
    [InlineData("cam01", "cmd", "phonebox/sentry/cam01/cmd")]
    [InlineData("a/b", "state", null)]
    [InlineData("+", "state", null)]
    [InlineData("#", "state", null)]
    [InlineData("", "state", null)]
    [InlineData("cam01", "secrets", null)]
    [InlineData("cam01", "../state", null)]
    public void TopicsAreBuiltOnlyFromSafeParts(string device, string leaf, string? expected) =>
        Assert.Equal(expected, SentryMqtt.Topic("phonebox/sentry", device, leaf));

    [Fact]
    public void TopicsStayWithinTheLimit()
    {
        Assert.Null(SentryMqtt.Topic("p", new string('d', 33), SentryMqtt.State)); // not a device id
        var topic = SentryMqtt.Topic(new string('p', SentryMqttConfig.MaxPrefix), new string('d', 32), SentryMqtt.Snapshot)!;
        Assert.True(topic.Length <= SentryMqtt.MaxTopic);
        // a prefix that is not a plain topic is replaced before anything is built from it
        Assert.Equal("phonebox/sentry/cam01/event", SentryMqtt.Topic("x/#", "cam01", SentryMqtt.Event));
    }

    [Theory]
    [InlineData("phonebox/sentry/cam01/cmd", "cam01")]
    [InlineData("phonebox/sentry/cam/01/cmd", null)]
    [InlineData("phonebox/sentry//cmd", null)]
    [InlineData("phonebox/sentry/cam01/cmd/x", null)]
    [InlineData("phonebox/sentry/cam01/state", null)]
    [InlineData("other/cam01/cmd", null)]
    [InlineData("phonebox/sentryx/cam01/cmd", null)]
    public void OnlyACommandTopicNamesADevice(string topic, string? device) =>
        Assert.Equal(device, SentryMqtt.CommandDevice("phonebox/sentry", topic));

    [Fact]
    public void TheCommandTopicIsSubscribedOnlyWhenAsked()
    {
        var cfg = new AgentConfig { Mqtt = new MqttConfig { Enabled = true, Host = "b" }, Sentry = new SentryConfig { Enabled = true } };
        Assert.Null(SentryMqtt.CommandFilter(cfg));
        cfg.Sentry.Mqtt.Commands = true;
        Assert.Equal("phonebox/sentry/+/cmd", SentryMqtt.CommandFilter(cfg));
        cfg.Sentry.Enabled = false;
        Assert.Null(SentryMqtt.CommandFilter(cfg));
        cfg.Sentry.Enabled = true;
        cfg.Mqtt.Enabled = false;
        Assert.Null(SentryMqtt.CommandFilter(cfg));
    }

    // ---------------------------------------------------------------- publishing

    [Fact]
    public async Task StateEventsAndPhotosArePublished()
    {
        using var broker = await MqttTestBroker.StartAsync();
        var (sentry, _) = await Start(broker, "\"enabled\":true,\"mqtt\":{\"publish\":true,\"topicPrefix\":\"home/cams\"}");
        sentry.State(Phone, "Pixel");
        await Until(() => On(broker, "home/cams/cam01/state").Count == 1, "the state");
        var state = On(broker, "home/cams/cam01/state")[0];
        Assert.Equal(("disarmed", true, 1), (state.Payload, state.Retain, state.Qos));

        sentry.Command(SentryService.Arm, Phone, addUnknown: false, "test");
        await Until(() => On(broker, "home/cams/cam01/state").Any(p => p.Payload == "armed"), "armed");

        Assert.Equal(SentryResult.Ok, sentry.Record(Phone, null, "motion", 1_700_000_000_123, 0.42, "zone 1"));
        await Until(() => On(broker, "home/cams/cam01/event").Count == 1, "the event");
        var ev = On(broker, "home/cams/cam01/event")[0];
        Assert.False(ev.Retain);
        Assert.Equal(1, ev.Qos);
        var json = JsonDocument.Parse(ev.Payload).RootElement;
        Assert.Equal("motion", json.GetProperty("type").GetString());
        Assert.Equal(1_700_000_000_123, json.GetProperty("at").GetInt64());
        Assert.Equal(0.42, json.GetProperty("value").GetDouble());
        Assert.Equal("zone 1", json.GetProperty("detail").GetString());
        Assert.Equal(Phone, json.GetProperty("device").GetString());
        Assert.Equal(_now, json.GetProperty("receivedAt").GetInt64());

        Assert.Equal(SentryResult.Ok, sentry.StoreSnapshot(Phone, null, "motion", null, SentryServiceTests.Jpeg));
        await Until(() => On(broker, "home/cams/cam01/snapshot").Count == 1, "the photo");
        var shot = On(broker, "home/cams/cam01/snapshot")[0];
        Assert.False(shot.Retain); // retained only when Settings says so
        Assert.Equal(1, shot.Qos);
        lock (broker.Published) Assert.Equal(SentryServiceTests.Jpeg, broker.PublishedBytes.Single(p => p.Topic == "home/cams/cam01/snapshot").Payload);

        // nothing heard from the phone for a minute: offline
        _now += SentryService.OfflineAfterMs;
        await Until(() => On(broker, "home/cams/cam01/state").Any(p => p.Payload == "offline"), "offline");
        Assert.All(On(broker, "home/cams/cam01/state"), p => Assert.True(p.Retain));
    }

    [Fact]
    public async Task APhotoIsRetainedWhenAsked()
    {
        using var broker = await MqttTestBroker.StartAsync();
        var (sentry, _) = await Start(broker, "\"enabled\":true,\"mqtt\":{\"publish\":true,\"retainSnapshot\":true}");
        sentry.StoreSnapshot(Phone, null, "request", null, SentryServiceTests.Jpeg);
        await Until(() => On(broker, "phonebox/sentry/cam01/snapshot").Count == 1, "the photo");
        Assert.True(On(broker, "phonebox/sentry/cam01/snapshot")[0].Retain);
    }

    [Fact]
    public async Task SensorsArePublishedAtMostOnceAMinute()
    {
        using var broker = await MqttTestBroker.StartAsync();
        var (sentry, _) = await Start(broker, "\"enabled\":true,\"mqtt\":{\"publish\":true}");
        sentry.Record(Phone, null, "battery", 1, 80, null);
        await Until(() => On(broker, "phonebox/sentry/cam01/sensors").Count == 1, "the sensors");
        var first = On(broker, "phonebox/sentry/cam01/sensors")[0];
        Assert.True(first.Retain);
        Assert.Equal(80, JsonDocument.Parse(first.Payload).RootElement.GetProperty("battery").GetDouble());
        sentry.Record(Phone, null, "light", 2, 3.5, null);
        sentry.Record(Phone, null, "proximity", 3, 1, null);
        await Task.Delay(2500); // two passes of the publisher
        Assert.Single(On(broker, "phonebox/sentry/cam01/sensors"));
        _mqttNow += SentryMqtt.SensorsEveryMs;
        await Until(() => On(broker, "phonebox/sentry/cam01/sensors").Count == 2, "the next minute's sensors");
        var second = JsonDocument.Parse(On(broker, "phonebox/sentry/cam01/sensors")[1].Payload).RootElement;
        Assert.Equal(3.5, second.GetProperty("light").GetDouble());
        Assert.Equal(1, second.GetProperty("proximity").GetDouble());
        Assert.Equal(80, second.GetProperty("battery").GetDouble());
        // a reading is an event on the event topic as well
        await Until(() => On(broker, "phonebox/sentry/cam01/event").Count == 3, "the readings as events");
    }

    private static bool Emptied(MqttTestBroker broker, string topic) => On(broker, topic).Any(p => p.Payload == "" && p.Retain);

    [Fact]
    public async Task RetainedMessagesAreTakenBackWhenTheyShouldNoLongerBeThere()
    {
        using var broker = await MqttTestBroker.StartAsync();
        var (sentry, _) = await Start(broker, "\"enabled\":true,\"mqtt\":{\"publish\":true,\"retainSnapshot\":true,\"topicPrefix\":\"a\"}");
        sentry.State(Phone, null);
        // live first: what comes before the first live pass is dropped, like anything while the broker is unreachable
        await Until(() => On(broker, "a/cam01/state").Count >= 1, "the state");
        sentry.Record(Phone, null, "battery", 1, 80, null);
        sentry.StoreSnapshot(Phone, null, "request", null, SentryServiceTests.Jpeg);
        await Until(() => On(broker, "a/cam01/snapshot").Count >= 1 && On(broker, "a/cam01/sensors").Count >= 1, "the retained photo");

        // "Retain the latest photo" turned off: the photo on the broker is emptied, the state and the sensors stay
        Rewrite(broker.Port, "\"enabled\":true,\"mqtt\":{\"publish\":true,\"topicPrefix\":\"a\"}");
        await Until(() => Emptied(broker, "a/cam01/snapshot"), "the photo emptied");
        Assert.False(Emptied(broker, "a/cam01/state"));
        Assert.False(Emptied(broker, "a/cam01/sensors"));

        // another prefix: everything under the old one is emptied, and the phone goes on under the new one
        Rewrite(broker.Port, "\"enabled\":true,\"mqtt\":{\"publish\":true,\"topicPrefix\":\"b\"}");
        await Until(() => Emptied(broker, "a/cam01/state") && Emptied(broker, "a/cam01/sensors"), "the old prefix emptied");
        await Until(() => On(broker, "b/cam01/state").Any(p => p.Payload == "disarmed"), "the state under the new prefix");

        // a forgotten phone leaves nothing behind
        sentry.Forget(Phone);
        await Until(() => Emptied(broker, "b/cam01/state") && Emptied(broker, "b/cam01/sensors") && Emptied(broker, "b/cam01/snapshot"), "the forgotten phone's topics emptied");
    }

    [Fact]
    public async Task TurningPublishingOffEmptiesTheRetainedTopics()
    {
        using var broker = await MqttTestBroker.StartAsync();
        var (sentry, _) = await Start(broker, "\"enabled\":true,\"mqtt\":{\"publish\":true}");
        sentry.State(Phone, null);
        await Until(() => On(broker, "phonebox/sentry/cam01/state").Count >= 1, "the state");
        Rewrite(broker.Port, "\"enabled\":true,\"mqtt\":{\"publish\":false}");
        await Until(() => Emptied(broker, "phonebox/sentry/cam01/state"), "the state emptied");
        // and Sentry turned off altogether does the same
        int Sent(string payload) => On(broker, "phonebox/sentry/cam01/state").Count(p => p.Payload == payload);
        var states = Sent("disarmed");
        Rewrite(broker.Port, "\"enabled\":true,\"mqtt\":{\"publish\":true}");
        await Until(() => Sent("disarmed") > states, "the state again");
        var emptied = Sent("");
        Rewrite(broker.Port, "\"enabled\":false,\"mqtt\":{\"publish\":true}");
        await Until(() => Sent("") > emptied, "the state emptied again");
    }

    [Fact]
    public async Task NothingIsPublishedUnlessAsked()
    {
        using var broker = await MqttTestBroker.StartAsync();
        var (sentry, _) = await Start(broker, "\"enabled\":true,\"mqtt\":{\"publish\":false}");
        sentry.State(Phone, null);
        sentry.Record(Phone, null, "battery", 1, 80, null);
        sentry.StoreSnapshot(Phone, null, "request", null, SentryServiceTests.Jpeg);
        await Task.Delay(2500);
        lock (broker.Published) Assert.DoesNotContain(broker.Published, p => p.Topic.StartsWith("phonebox/sentry", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- commands

    [Fact]
    public async Task CommandsArmDisarmAndAskForAPhoto()
    {
        using var broker = await MqttTestBroker.StartAsync();
        var (sentry, _) = await Start(broker, "\"enabled\":true,\"mqtt\":{\"commands\":true}", publisher: false);
        sentry.State(Phone, null);
        await broker.Publish("phonebox/sentry/cam01/cmd", "arm");
        await Until(() => sentry.State(Phone, null).Armed, "armed");
        await broker.Publish("phonebox/sentry/cam01/cmd", "snapshot");
        await Until(() => sentry.State(Phone, null).SnapshotRequest is not null, "a photo request");
        await broker.Publish("phonebox/sentry/cam01/cmd", "self-destruct");
        await broker.Publish("phonebox/sentry/ghost1/cmd", "arm"); // a phone that never ran Sentry
        await broker.Publish("phonebox/sentry/cam01/cmd", "disarm");
        await Until(() => !sentry.State(Phone, null).Armed, "disarmed");
        Assert.Single(sentry.Status());
        // the panels heard each change
        Assert.Contains(_push!.Since(0), e => e.Kind == "sentry" && e.Data!.Value.GetProperty("armed").GetBoolean());
    }

    [Fact]
    public async Task ARetainedCommandIsIgnored()
    {
        using var broker = await MqttTestBroker.StartAsync();
        // left on the broker before the agent connects: delivered as retained when it subscribes
        await broker.Publish("phonebox/sentry/cam01/cmd", "arm", retain: true);
        var store = Store(broker.Port, "\"enabled\":true,\"mqtt\":{\"commands\":true}");
        _push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "data.json"));
        var sentry = new SentryService(store, _push, NullLogger.Instance, Path.Combine(_dir, "sentry"), () => _now, null);
        sentry.State(Phone, null);
        var mqtt = new MqttConnection(store, new ListLogger<MqttConnection>(), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(60), _push, sentry);
        await mqtt.StartAsync(CancellationToken.None);
        _running.Add(new Stop(() => mqtt.StopAsync(CancellationToken.None)));
        await Until(() => mqtt.Status.LastMessageAt is not null, "the retained message");
        await Task.Delay(300);
        Assert.False(sentry.State(Phone, null).Armed);
    }

    [Fact]
    public async Task WithoutCommandsTheTopicIsNotEvenSubscribed()
    {
        using var broker = await MqttTestBroker.StartAsync();
        var (sentry, mqtt) = await Start(broker, "\"enabled\":true,\"mqtt\":{\"commands\":false,\"publish\":true}", publisher: false);
        sentry.State(Phone, null);
        await broker.Publish("phonebox/sentry/cam01/cmd", "arm");
        await Task.Delay(500);
        Assert.Null(mqtt.Status.LastMessageAt); // nothing arrived at all
        Assert.False(sentry.State(Phone, null).Armed);
    }
}
