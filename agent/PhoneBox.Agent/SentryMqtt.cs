using System.Text.Json;
using System.Threading.Channels;

namespace PhoneBox.Agent;

/// <summary>
/// Sentry over MQTT, on the connection Settings › General › MQTT holds (<see cref="MqttConnection"/>), so its rules apply
/// here too: the broker's certificate is checked, and a login travels without TLS only to a broker on this computer, the
/// local network or Tailscale. Topics, each under the prefix set in Settings (default <c>phonebox/sentry</c>):
/// <list type="bullet">
/// <item><c>&lt;prefix&gt;/&lt;device&gt;/state</c>, retained: <c>armed</c>, <c>disarmed</c> or <c>offline</c> (nothing
/// heard from the phone for a minute).</item>
/// <item><c>&lt;prefix&gt;/&lt;device&gt;/event</c>, QoS 1: each event as JSON, with the device and the agent's receive time.</item>
/// <item><c>&lt;prefix&gt;/&lt;device&gt;/snapshot</c>, QoS 1: each photo as a JPEG, retained only when Settings says so.</item>
/// <item><c>&lt;prefix&gt;/&lt;device&gt;/sensors</c>, retained: battery, light and proximity, at most once a minute.</item>
/// <item><c>&lt;prefix&gt;/&lt;device&gt;/cmd</c>, subscribed only while commands are on: <c>arm</c>, <c>disarm</c> or
/// <c>snapshot</c> (see <see cref="SentryService.MqttCommand"/>). Whoever may publish there can arm and disarm.</item>
/// </list>
/// What goes out while the broker is unreachable is dropped, apart from the state and the sensors, which are sent again
/// (retained) with every new connection.
/// <para>
/// A retained message stays on the broker until it is replaced or emptied, so what Sentry retained is taken back (an
/// empty retained message) when it should no longer be there: the photo when "Retain the latest photo" is turned off;
/// the state, the sensors and the photo of a phone that is forgotten; all of them when publishing (or Sentry) is turned
/// off, and under the old prefix when the prefix changes. A change made while the broker is out of reach is caught up
/// with on the next connection. What this agent cannot know of (a change made while it was not running, another broker)
/// stays until it is cleared on the broker.
/// </para>
/// </summary>
public sealed class SentryMqtt(ConfigStore config, SentryService sentry, MqttConnection mqtt, ILogger<SentryMqtt> log) : BackgroundService
{
    public const string State = "state", Event = "event", Snapshot = "snapshot", Sensors = "sensors", Cmd = "cmd";
    private static readonly string[] Leaves = [State, Event, Snapshot, Sensors, Cmd];
    /// <summary>The longest topic the agent publishes or subscribes to.</summary>
    public const int MaxTopic = 200;
    /// <summary>Sensor readings go out at most this often per phone.</summary>
    internal const long SensorsEveryMs = 60_000;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private sealed record Outgoing(string Topic, byte[] Payload, bool Retain);

    // events and photos waiting for the next pass: a few at most, the oldest dropped (photos are up to 1.5 MB each)
    private readonly Channel<(string Device, string Leaf, byte[] Payload)> _queue =
        Channel.CreateBounded<(string, string, byte[])>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Dictionary<string, string> _stateSent = new(StringComparer.Ordinal); // topic -> state sent on this connection
    private readonly Dictionary<string, (long Version, long At)> _sensorsSent = new(StringComparer.Ordinal);
    private long _generation = -1;
    private Func<long> _now = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    /// <summary>The settings of the last pass (null before the first): a change from them may leave retained messages to take back.</summary>
    private (bool Publishing, string Prefix, bool RetainSnapshot)? _last;
    /// <summary>Retained topics to empty on the broker, as soon as it is reachable.</summary>
    private readonly HashSet<string> _clear = new(StringComparer.Ordinal);
    /// <summary>Bounds what waits to be emptied (32 phones, 3 topics each, a few prefix changes).</summary>
    private const int MaxClear = 1000;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _forgotten = new();

    /// <summary>For tests: the clock the sensor throttle reads.</summary>
    internal Func<long> Clock { set => _now = value; }

    /// <summary>
    /// A topic of a phone, or null when it would not be a safe one: the device id must be one a phone may have (letters and
    /// digits), the last level one of the fixed ones, and the whole a plain topic (no wildcard, not $SYS) of at most
    /// <see cref="MaxTopic"/> characters.
    /// </summary>
    internal static string? Topic(string prefix, string device, string leaf)
    {
        if (PhoneKeys.CleanDevice(device) is null || !Leaves.Contains(leaf)) return null;
        var topic = SentryMqttConfig.CleanPrefix(prefix) + "/" + device + "/" + leaf;
        return topic.Length <= MaxTopic && MqttConfig.ValidTopic(topic) ? topic : null;
    }

    /// <summary>The command topic filter (&lt;prefix&gt;/+/cmd) while Sentry and its MQTT commands are on, else null.</summary>
    internal static string? CommandFilter(AgentConfig all) =>
        all.Mqtt.Configured && all.Sentry.Enabled && all.Sentry.Mqtt.Commands
            ? SentryMqttConfig.CleanPrefix(all.Sentry.Mqtt.TopicPrefix) + "/+/" + Cmd
            : null;

    /// <summary>The device a command topic is for (&lt;prefix&gt;/&lt;device&gt;/cmd exactly), or null for any other topic.</summary>
    internal static string? CommandDevice(string prefix, string topic)
    {
        var head = SentryMqttConfig.CleanPrefix(prefix) + "/";
        const string tail = "/" + Cmd;
        if (!topic.StartsWith(head, StringComparison.Ordinal) || !topic.EndsWith(tail, StringComparison.Ordinal) || topic.Length <= head.Length + tail.Length)
            return null;
        return PhoneKeys.CleanDevice(topic[head.Length..^tail.Length]);
    }

    private bool Publishing(AgentConfig all) => all.Sentry.Enabled && all.Sentry.Mqtt.Publish && all.Mqtt.Configured;

    private void OnEvent(SentryEvent e)
    {
        if (!Publishing(config.Get())) return;
        var json = JsonSerializer.SerializeToUtf8Bytes(new { type = e.Type, at = e.At, value = e.Value, detail = e.Detail, device = e.Device, receivedAt = e.ReceivedAt }, Web);
        _queue.Writer.TryWrite((e.Device, Event, json));
    }

    private void OnSnapshot(SentrySnapshot s)
    {
        if (Publishing(config.Get())) _queue.Writer.TryWrite((s.Device, Snapshot, s.Jpeg));
    }

    private void OnForgotten(string device) => _forgotten.Enqueue(device);

    private void Clear(string prefix, IEnumerable<string> devices, params string[] leaves)
    {
        foreach (var device in devices)
            foreach (var leaf in leaves)
                if (_clear.Count < MaxClear && Topic(prefix, device, leaf) is { } topic) _clear.Add(topic);
    }

    /// <summary>
    /// Notes the retained topics a settings change (or a forgotten phone) leaves behind, compared with the last pass.
    /// </summary>
    private void NoteClears(AgentConfig all)
    {
        var now = (Publishing: Publishing(all), Prefix: all.Sentry.Mqtt.TopicPrefix, RetainSnapshot: all.Sentry.Mqtt.RetainSnapshot);
        var gone = new List<string>();
        while (_forgotten.TryDequeue(out var device)) gone.Add(device);
        // a forgotten phone's topics are only there if they were published under the settings of the last pass
        if (_last is { Publishing: true } before) Clear(before.Prefix, gone, State, Sensors, Snapshot);
        if (_last is { Publishing: true } was && (was.Prefix != now.Prefix || !now.Publishing || (was.RetainSnapshot && !now.RetainSnapshot)))
        {
            var devices = sentry.MqttView().Select(v => v.Device);
            if (was.Prefix != now.Prefix || !now.Publishing) Clear(was.Prefix, devices, State, Sensors, Snapshot);
            else Clear(was.Prefix, devices, Snapshot);
        }
        _last = now;
    }

    /// <summary>Empties the noted retained topics; false when the connection went away meanwhile.</summary>
    private async Task<bool> ClearAsync(CancellationToken ct)
    {
        foreach (var topic in _clear.ToList())
        {
            var result = await SendAsync(new(topic, [], true), ct);
            if (result is MqttPublishResult.NotConnected) return false;
            // refused (an access list): asking again every second would not change that
            _clear.Remove(topic);
            // published again when it is wanted there (the same prefix back, say)
            _stateSent.Remove(topic);
            _sensorsSent.Remove(topic);
        }
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        sentry.EventRecorded += OnEvent;
        sentry.SnapshotStored += OnSnapshot;
        sentry.Forgotten += OnForgotten;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await PassAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { log.LogWarning("sentry: MQTT: {Message}", ex.Message); }
                // an event or a photo goes out at once; the state and the sensors are looked at every second
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tick.CancelAfter(TimeSpan.FromSeconds(1));
                try { await _queue.Reader.WaitToReadAsync(tick.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            sentry.EventRecorded -= OnEvent;
            sentry.SnapshotStored -= OnSnapshot;
            sentry.Forgotten -= OnForgotten;
        }
    }

    /// <summary>
    /// One pass: the retained topics left to empty, the states and sensors that changed (all of them on a new
    /// connection), then the waiting events and photos.
    /// </summary>
    internal async Task PassAsync(CancellationToken ct)
    {
        var all = config.Get();
        NoteClears(all);
        if (_clear.Count > 0 && mqtt.IsLive && !await ClearAsync(ct)) return;
        if (!Publishing(all) || !mqtt.IsLive)
        {
            // nothing goes out: what waited is dropped, and the next connection gets every state again
            while (_queue.Reader.TryRead(out _)) { }
            _stateSent.Clear();
            _sensorsSent.Clear();
            return;
        }
        if (mqtt.Generation != _generation)
        {
            _generation = mqtt.Generation;
            _stateSent.Clear();
            _sensorsSent.Clear();
        }
        var prefix = all.Sentry.Mqtt.TopicPrefix;
        var now = _now();
        foreach (var view in sentry.MqttView())
        {
            if (Topic(prefix, view.Device, State) is { } stateTopic && _stateSent.GetValueOrDefault(stateTopic) != view.State)
            {
                if (await SendAsync(new(stateTopic, System.Text.Encoding.UTF8.GetBytes(view.State), true), ct) is not MqttPublishResult.Sent) return;
                _stateSent[stateTopic] = view.State;
            }
            if (view.SensorsVersion > 0 && Topic(prefix, view.Device, Sensors) is { } sensorsTopic
                && (!_sensorsSent.TryGetValue(sensorsTopic, out var sent) || (sent.Version != view.SensorsVersion && now - sent.At >= SensorsEveryMs)))
            {
                if (await SendAsync(new(sensorsTopic, JsonSerializer.SerializeToUtf8Bytes(view.Sensors, Web), true), ct) is not MqttPublishResult.Sent) return;
                _sensorsSent[sensorsTopic] = (view.SensorsVersion, now);
            }
        }
        while (_queue.Reader.TryRead(out var item))
        {
            if (Topic(prefix, item.Device, item.Leaf) is not { } topic) continue;
            var retain = item.Leaf == Snapshot && all.Sentry.Mqtt.RetainSnapshot;
            if (await SendAsync(new(topic, item.Payload, retain), ct) is MqttPublishResult.NotConnected) return;
        }
    }

    // QoS 1 for everything: a state, an event or a photo should arrive once at least
    private Task<MqttPublishResult> SendAsync(Outgoing o, CancellationToken ct) => mqtt.PublishAsync(o.Topic, o.Payload, 1, o.Retain, ct);
}
