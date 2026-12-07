using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>One entry of a phone's Sentry log, as the agent keeps and serves it.</summary>
/// <param name="At">The phone's clock (unix ms), as it sent it.</param>
/// <param name="ReceivedAt">The agent's clock when it arrived: what the log is ordered and kept by.</param>
public sealed record SentryEvent(string Device, string Type, long At, double? Value, string? Detail, long ReceivedAt);

/// <summary>What the phone's Sentry service reads every few seconds (GET /api/sentry/state).</summary>
public sealed record SentryState(bool Enabled, bool Armed, int Sensitivity, int CooldownSec, bool SnapshotOnMotion, bool TamperAlert,
    string Camera, string? SnapshotRequest);

/// <summary>A stored photo, newest first in <see cref="SentryService.Snapshot"/>.</summary>
public sealed record SentrySnapshot(string Device, long At, string Reason, byte[] Jpeg);

/// <summary>A phone's state as MQTT publishes it (see <see cref="SentryMqtt"/>).</summary>
internal sealed record SentryMqttView(string Device, string State, long SensorsVersion, object Sensors);

internal enum SentryResult { Ok, Off, Ignored, Invalid, TooMany, Full, Failed }

/// <summary>
/// Sentry on the agent's side: each phone's armed state, its event log and its photos.
/// <list type="bullet">
/// <item>A phone is known by the device id its key proves (see <see cref="SentryEndpoints"/>), never by anything in a body.</item>
/// <item>Everything lives in an owner-only <c>sentry</c> folder next to the settings, one folder per phone named by a hash
/// of its id: no file or folder name is ever made from what a request sent. The log and the photos are bounded by the
/// settings (keepEvents, keepSnapshots); the oldest go first.</item>
/// <item>Changes reach the panels as a <c>sentry</c> event on the push channel (the phone's own service reacts to it at
/// once; its poll of the state is the fallback), motion and tamper as a notification, and MQTT through
/// <see cref="SentryMqtt"/>.</item>
/// <item>Each phone may send a limited number of events and photos a minute, so a broken or hostile app cannot fill
/// the disk, the push queue or the broker.</item>
/// </list>
/// </summary>
public sealed partial class SentryService
{
    public static readonly string[] EventTypes = ["armed", "disarmed", "motion", "tamper", "light", "proximity", "battery", "error"];
    /// <summary>Readings that only update the phone's sensor values: they are not kept in the log, which they would flood.</summary>
    private static readonly string[] SensorTypes = ["light", "proximity", "battery"];
    public static readonly string[] Reasons = ["motion", "request", "tamper"];
    public const string FolderName = "sentry";
    public const int MaxEventBytes = 4 * 1024;
    /// <summary>1.5 MB: a 1600-pixel JPEG at quality 80 is a few hundred KB, so this leaves room without inviting abuse.</summary>
    public const int MaxSnapshotBytes = 1536 * 1024;
    public const int MaxDetail = 200;
    /// <summary>Phones the agent keeps Sentry data for; more than any household runs (Settings can forget one).</summary>
    public const int MaxDevices = 32;
    public const int EventsPerMinute = 60;
    /// <summary>
    /// Light, proximity and battery readings have a share of their own, so a flapping sensor cannot use up the one that
    /// motion, tamper and arming need. The app sends at most about 14 a minute (light and battery once a minute,
    /// proximity once in 5 seconds).
    /// </summary>
    public const int SensorsPerMinute = 30;
    public const int SnapshotsPerMinute = 20;
    /// <summary>A phone that sent no request for this long (Sentry's own, or its panel's) counts as offline (MQTT state, status).</summary>
    internal const long OfflineAfterMs = 60_000;
    /// <summary>A photo request the phone did not answer is dropped after this long, so a phone that comes back later does not take a stale one.</summary>
    internal const long SnapshotRequestMs = 120_000;
    /// <summary>How long a motion or tamper alert keeps a rule's condition true (rules check once a second, see <see cref="RuleEngine"/>).</summary>
    internal const long RuleHoldMs = 15_000;
    /// <summary>
    /// How far the phone's clock (an event's <c>at</c>) is believed: up to a minute ahead of ours and a day behind, which
    /// covers a computer that was off overnight while the phone queued. Outside that the agent's own clock counts.
    /// </summary>
    internal const long PhoneAheadMs = 60_000, PhoneBehindMs = 24 * 3600_000L;
    /// <summary>The two clocks and the phone's own timers differ a little: a cooldown is met this much early.</summary>
    internal const long CooldownSlackMs = 1_000;
    /// <summary>
    /// A phone's armed or disarmed report counts against a later command only when it is older than the command by more
    /// than this: a report that follows a command at once (the camera could not start) is about that command, even if
    /// the phone's clock is a few seconds behind ours.
    /// </summary>
    internal const long ReportSlackMs = 10_000;
    private const string StateFile = "state.json";
    private const UnixFileMode PrivateDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private sealed class Device(string id, string folder)
    {
        public string Id { get; } = id;
        public string Folder { get; } = folder;
        public string? Model;
        public bool Armed;
        public long LastSeen;
        public SentryEvent? LastEvent;
        public double? Battery, Light, Proximity;
        public long SensorsAt, SensorsVersion;
        public readonly List<SentryEvent> Events = []; // oldest first
        public readonly List<(string File, long At, string Reason)> Snapshots = []; // oldest first
        public string? SnapshotRequest;
        public long SnapshotRequestAt;
        // the agent's clock (rules hold by it) and the phone's (the cooldown runs on it, so queued alerts are not lost)
        public long LastMotion = long.MinValue / 2, LastTamper = long.MinValue / 2;
        public long LastMotionAt = long.MinValue / 2, LastTamperAt = long.MinValue / 2;
        /// <summary>When an arm or disarm command was last given for this phone (agent clock); a stale report of the phone's does not undo it.</summary>
        public long CommandAt = long.MinValue / 2;
        public long WindowStart;
        public int EventsInWindow, SensorsInWindow, SnapshotsInWindow;
    }

    /// <summary>The file a phone's state and log are kept in.</summary>
    private sealed class Stored
    {
        public string? Device { get; set; }
        public string? Model { get; set; }
        public bool Armed { get; set; }
        public double? Battery { get; set; }
        public double? Light { get; set; }
        public double? Proximity { get; set; }
        public long SensorsAt { get; set; }
        public List<StoredEvent>? Events { get; set; }
    }

    private sealed class StoredEvent
    {
        public string? Type { get; set; }
        public long At { get; set; }
        public double? Value { get; set; }
        public string? Detail { get; set; }
        public long ReceivedAt { get; set; }
    }

    private readonly ConfigStore _config;
    private readonly PushStore? _push;
    private readonly ILogger _log;
    private readonly Func<long> _now;
    private readonly Func<DateTime> _localNow;
    private readonly Func<string, long>? _lastRequest;
    private readonly string _root;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Device> _devices = new(StringComparer.Ordinal);
    private bool _rootRefused;

    /// <summary>Raised (outside the lock) for every event the phone sent that was accepted, sensor readings included.</summary>
    internal event Action<SentryEvent>? EventRecorded;
    /// <summary>Raised (outside the lock) for every photo stored.</summary>
    internal event Action<SentrySnapshot>? SnapshotStored;
    /// <summary>Raised (outside the lock) when a phone is forgotten, so its retained MQTT topics can be emptied.</summary>
    internal event Action<string>? Forgotten;

    // any request of a phone's over USB or Wi-Fi shows it is there, not only Sentry's own: a disarmed phone's service
    // does not poll, and its panel's requests are what is left to see it by
    public SentryService(ConfigStore config, PushStore push, ILogger<SentryService> log)
        : this(config, push, log, null, null, null, PhoneRegistry.LastRequest) { }

    /// <param name="root">The sentry folder (default: next to the settings file).</param>
    /// <param name="nowMs">The clock (unix ms); tests move it.</param>
    /// <param name="localNow">This computer's local time, for the night window.</param>
    /// <param name="lastRequest">When a phone (by its device id) last sent any request (unix ms, 0 for never); null: only Sentry's own count.</param>
    internal SentryService(ConfigStore config, PushStore? push, ILogger log, string? root, Func<long>? nowMs, Func<DateTime>? localNow,
        Func<string, long>? lastRequest = null)
    {
        _config = config;
        _push = push;
        _log = log;
        _now = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _localNow = localNow ?? (() => DateTime.Now);
        _lastRequest = lastRequest;
        _root = root ?? Path.Combine(config.DataDir, FolderName);
        Load();
    }

    public string Root => _root;

    // ---------------------------------------------------------------- files

    /// <summary>
    /// The folder of a phone: a hash of its id, so the folder name never comes from a request as it was sent (an id is
    /// letters and digits anyway; this keeps it so if that rule ever changes).
    /// </summary>
    internal static string FolderOf(string device) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("phonebox-sentry\n" + device)))[..16].ToLowerInvariant();

    [GeneratedRegex("^[0-9a-f]{16}$")]
    private static partial Regex FolderName16();

    [GeneratedRegex(@"^(\d{13})-(motion|request|tamper)\.jpg$")]
    private static partial Regex SnapshotName();

    /// <summary>
    /// Makes <paramref name="dir"/> a folder only its owner can open (0700 on macOS and Linux; Windows keeps the profile's
    /// permissions). A folder that is a link is refused: the photos must not land wherever it points.
    /// </summary>
    internal static bool EnsurePrivateDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                var info = new DirectoryInfo(dir);
                if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(dir) != PrivateDir) File.SetUnixFileMode(dir, PrivateDir);
                return true;
            }
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
            else Directory.CreateDirectory(dir, PrivateDir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private bool RootReady()
    {
        if (EnsurePrivateDir(_root)) return true;
        if (!_rootRefused) _log.LogWarning("sentry: the folder {Dir} cannot be used (a link, or not writable): nothing is saved", _root);
        _rootRefused = true;
        return false;
    }

    private void Load()
    {
        if (!Directory.Exists(_root) || !RootReady()) return;
        var cfg = _config.Get().Sentry;
        foreach (var dir in Directory.EnumerateDirectories(_root))
        {
            if (_devices.Count >= MaxDevices) break;
            var name = Path.GetFileName(dir);
            var file = Path.Combine(dir, StateFile);
            if (!FolderName16().IsMatch(name) || !File.Exists(file) || !EnsurePrivateDir(dir)) continue;
            try
            {
                AppPaths.RestrictToOwner(file);
                var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(file), ConfigStore.ReadOpts);
                // the folder must be the one the id hashes to: a folder copied or renamed by hand is not taken for another phone
                if (PhoneKeys.CleanDevice(stored?.Device) is not { } id || FolderOf(id) != name) continue;
                var d = new Device(id, dir)
                {
                    Model = PhoneKeys.CleanModel(stored!.Model), Armed = stored.Armed, Battery = Finite(stored.Battery),
                    Light = Finite(stored.Light), Proximity = Finite(stored.Proximity), SensorsAt = stored.SensorsAt,
                };
                foreach (var e in stored.Events ?? [])
                    if (e?.Type is { } t && (EventTypes.Contains(t) || t == "snapshot") && !SensorTypes.Contains(t))
                        d.Events.Add(new SentryEvent(id, t, e.At, Finite(e.Value), CleanDetail(e.Detail), e.ReceivedAt));
                d.Events.Sort((a, b) => a.ReceivedAt.CompareTo(b.ReceivedAt));
                if (d.Events.Count > cfg.KeepEvents) d.Events.RemoveRange(0, d.Events.Count - cfg.KeepEvents);
                d.LastEvent = d.Events.LastOrDefault();
                d.LastSeen = Math.Max(d.LastEvent?.ReceivedAt ?? 0, d.SensorsAt);
                foreach (var jpg in Directory.EnumerateFiles(dir, "*.jpg"))
                    if (SnapshotName().Match(Path.GetFileName(jpg)) is { Success: true } m)
                        d.Snapshots.Add((Path.GetFileName(jpg), long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), m.Groups[2].Value));
                d.Snapshots.Sort((a, b) => string.CompareOrdinal(a.File, b.File));
                TrimSnapshotsLocked(d, cfg.KeepSnapshots);
                _devices[id] = d;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or FormatException)
            {
                // a damaged file: that phone starts empty, its photos stay on disk until the next one replaces them
                _log.LogWarning("sentry: could not read {File}: {Message}", file, ex.Message);
            }
        }
    }

    // under _lock: written beside, then moved over, so a reader never sees half a log
    private void SaveLocked(Device d)
    {
        if (!RootReady() || !EnsurePrivateDir(d.Folder)) return;
        var path = Path.Combine(d.Folder, StateFile);
        try
        {
            var stored = new Stored
            {
                Device = d.Id, Model = d.Model, Armed = d.Armed, Battery = d.Battery, Light = d.Light, Proximity = d.Proximity, SensorsAt = d.SensorsAt,
                Events = d.Events.Select(e => new StoredEvent { Type = e.Type, At = e.At, Value = e.Value, Detail = e.Detail, ReceivedAt = e.ReceivedAt }).ToList(),
            };
            var tmp = path + ".tmp";
            AppPaths.WriteAllTextPrivate(tmp, JsonSerializer.Serialize(stored, ConfigStore.WriteOpts));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("sentry: could not save {File}: {Message}", path, ex.Message);
        }
    }

    // under _lock: the oldest photos beyond the limit go, from the list and from the disk
    private void TrimSnapshotsLocked(Device d, int keep)
    {
        while (d.Snapshots.Count > keep)
        {
            var oldest = d.Snapshots[0];
            d.Snapshots.RemoveAt(0);
            try { File.Delete(Path.Combine(d.Folder, oldest.File)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogWarning("sentry: could not delete an old photo: {Message}", ex.Message); }
        }
    }

    // ---------------------------------------------------------------- helpers

    private static double? Finite(double? v) => v is { } x && double.IsFinite(x) && Math.Abs(x) <= 1e9 ? x : null;

    /// <summary>A phone's text, as data: control characters out, at most <see cref="MaxDetail"/> characters.</summary>
    internal static string? CleanDetail(string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return null;
        var t = new string(detail.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (t.Length > MaxDetail) t = t[..MaxDetail];
        // a cut must not leave half a surrogate pair, which JSON cannot carry
        if (t.Length > 0 && char.IsHighSurrogate(t[^1])) t = t[..^1];
        return t.Length == 0 ? null : t;
    }

    // under _lock: the phone's entry, made on its first use while there is room
    private Device? GetOrCreateLocked(string id)
    {
        if (_devices.TryGetValue(id, out var d)) return d;
        if (_devices.Count >= MaxDevices || PhoneKeys.CleanDevice(id) is null) return null;
        return _devices[id] = new Device(id, Path.Combine(_root, FolderOf(id)));
    }

    private enum Share { Events, Sensors, Snapshots }

    // under _lock: false once the phone has used up this share of this minute
    private static bool AllowLocked(Device d, long now, Share share)
    {
        if (now - d.WindowStart >= 60_000 || now < d.WindowStart) { d.WindowStart = now; d.EventsInWindow = 0; d.SensorsInWindow = 0; d.SnapshotsInWindow = 0; }
        return share switch
        {
            Share.Snapshots => ++d.SnapshotsInWindow <= SnapshotsPerMinute,
            Share.Sensors => ++d.SensorsInWindow <= SensorsPerMinute,
            _ => ++d.EventsInWindow <= EventsPerMinute,
        };
    }

    /// <summary>
    /// The time an event happened: the phone's <paramref name="at"/> while it is believable (see <see cref="PhoneAheadMs"/>),
    /// else <paramref name="now"/>. A phone that queued while the computer was away sends its alerts in a burst; judged
    /// by when they arrive, all but the first would fall within the cooldown.
    /// </summary>
    internal static long EventTime(long at, long now) => at <= now + PhoneAheadMs && at >= now - PhoneBehindMs ? at : now;

    // the cooldown on the phone's clock; when that went back (the phone's clock was set, or the events came out of
    // order) the agent's clock decides instead, so a clock change cannot silence alerts for as long as it stepped back
    private static bool CooledDown(long at, long lastAt, long now, long last, long cooldown) =>
        at >= lastAt ? at - lastAt >= cooldown - CooldownSlackMs : now - last >= cooldown;

    // under _lock: the oldest events and photos beyond the limits go (also after the limits were lowered)
    private bool TrimLocked(Device d, SentryConfig cfg)
    {
        var trimmed = false;
        if (d.Events.Count > cfg.KeepEvents)
        {
            d.Events.RemoveRange(0, d.Events.Count - cfg.KeepEvents);
            d.LastEvent = d.Events.LastOrDefault();
            trimmed = true;
        }
        if (d.Snapshots.Count > cfg.KeepSnapshots)
        {
            TrimSnapshotsLocked(d, cfg.KeepSnapshots);
            trimmed = true;
        }
        return trimmed;
    }

    // under _lock: every phone within the limits the settings give now
    private void ApplyLimitsLocked(SentryConfig cfg)
    {
        foreach (var d in _devices.Values)
            if (TrimLocked(d, cfg)) SaveLocked(d);
    }

    /// <summary>
    /// Brings every phone within Events kept and Photos kept: called when the settings are saved, and before anything
    /// is read, so a lowered limit (also one edited by hand in the file) takes effect at once instead of at the phone's
    /// next event or photo.
    /// </summary>
    public void ApplyLimits()
    {
        var cfg = _config.Get().Sentry;
        lock (_lock) ApplyLimitsLocked(cfg);
    }

    /// <summary>The last time the agent heard anything from the phone: Sentry's own requests, or any other of its requests.</summary>
    private long SeenLocked(Device d) => Math.Max(d.LastSeen, _lastRequest?.Invoke(d.Id) ?? 0);

    private static void ExpireRequestLocked(Device d, long now)
    {
        if (d.SnapshotRequest is not null && now - d.SnapshotRequestAt > SnapshotRequestMs) d.SnapshotRequest = null;
    }

    private static void AddEventLocked(Device d, SentryEvent e, int keep)
    {
        d.Events.Add(e);
        if (d.Events.Count > keep) d.Events.RemoveRange(0, d.Events.Count - keep);
        d.LastEvent = e;
    }

    /// <summary>The name Settings › Phones gives the phone, else its model, else its id.</summary>
    private static string NameOf(AgentConfig cfg, string id, string? model) =>
        cfg.Phones.FirstOrDefault(p => p.Id == id)?.Name is { Length: > 0 } name ? name : model ?? id;

    private void EmitState(string device, bool armed, string? request, long? snapshotAt) =>
        // the push channel goes to every panel; each phone answers it by reading its own state (GET /api/sentry/state),
        // so the payload is a hint, and the device id is there for other listeners
        _push?.Emit("sentry", JsonSerializer.SerializeToElement(new { device, armed, snapshotRequest = request, snapshotAt }));

    // ---------------------------------------------------------------- the phone

    /// <summary>
    /// The phone's poll. A phone is added to Sentry by its first poll while Sentry is on (nothing is kept for phones while
    /// it is off); the answer always says whether Sentry is on, so a running service stops when it is turned off.
    /// </summary>
    public SentryState State(string device, string? model)
    {
        var cfg = _config.Get().Sentry;
        var now = _now();
        lock (_lock)
        {
            var d = cfg.Enabled ? GetOrCreateLocked(device) : _devices.GetValueOrDefault(device);
            if (d is not null)
            {
                d.LastSeen = now;
                d.Model = PhoneKeys.CleanModel(model) ?? d.Model;
                ExpireRequestLocked(d, now);
            }
            return new SentryState(cfg.Enabled, cfg.Enabled && d?.Armed == true, cfg.Sensitivity, cfg.CooldownSec, cfg.SnapshotOnMotion,
                cfg.TamperAlert, cfg.Camera, cfg.Enabled ? d?.SnapshotRequest : null);
        }
    }

    /// <summary>
    /// An event the phone sent (already parsed and checked by the endpoint). Motion and tamper count only while the
    /// phone is armed and not within the cooldown of the previous one (by the phone's clock, see <see cref="EventTime"/>);
    /// tamper only while tamper alerts are on. Armed and disarmed are believed unless older than the last command.
    /// Sensor readings update the phone's values without entering the log.
    /// </summary>
    internal SentryResult Record(string device, string? model, string type, long at, double? value, string? detail)
    {
        var all = _config.Get();
        var cfg = all.Sentry;
        if (!cfg.Enabled)
        {
            // a phone that stops because Sentry was turned off says so: a phone already known is noted as disarmed, so
            // it is not armed again by surprise when Sentry comes back on; anything else waits for Sentry to be on
            if (type != "disarmed") return SentryResult.Off;
            lock (_lock)
            {
                if (!_devices.TryGetValue(device, out var known)) return SentryResult.Off;
                if (known.Armed) { known.Armed = false; SaveLocked(known); }
            }
            return SentryResult.Ok;
        }
        if (!EventTypes.Contains(type)) return SentryResult.Invalid;
        value = Finite(value);
        if (SensorTypes.Contains(type) && value is null) return SentryResult.Invalid;
        var now = _now();
        SentryEvent ev;
        bool armedChanged = false, alert = false, armed;
        string? request;
        string name;
        lock (_lock)
        {
            if (GetOrCreateLocked(device) is not { } d) return SentryResult.Full;
            d.LastSeen = now;
            d.Model = PhoneKeys.CleanModel(model) ?? d.Model;
            if (!AllowLocked(d, now, SensorTypes.Contains(type) ? Share.Sensors : Share.Events)) return SentryResult.TooMany;
            var cooldown = cfg.CooldownSec * 1000L;
            var when = EventTime(at, now);
            switch (type)
            {
                case "motion":
                    if (!d.Armed || !CooledDown(when, d.LastMotionAt, now, d.LastMotion, cooldown)) return SentryResult.Ignored;
                    d.LastMotion = now;
                    d.LastMotionAt = when;
                    alert = true;
                    break;
                case "tamper":
                    if (!cfg.TamperAlert || !d.Armed || !CooledDown(when, d.LastTamperAt, now, d.LastTamper, cooldown)) return SentryResult.Ignored;
                    d.LastTamper = now;
                    d.LastTamperAt = when;
                    alert = true;
                    break;
                case "armed":
                case "disarmed":
                    // the phone armed or disarmed itself (its own widget or notification, or it could not start its
                    // camera): its word wins, so the agent shows what the phone really does. Unless it is older than the
                    // last command: a disarm made on the phone while the computer was out of reach arrives late, and
                    // undoes an arm sent before it, but not one sent after it.
                    if (when < d.CommandAt - ReportSlackMs) return SentryResult.Ignored;
                    armedChanged = d.Armed != (type == "armed");
                    d.Armed = type == "armed";
                    break;
                case "battery": d.Battery = value; break;
                case "light": d.Light = value; break;
                case "proximity": d.Proximity = value; break;
            }
            ev = new SentryEvent(device, type, at, value, CleanDetail(detail), now);
            if (SensorTypes.Contains(type))
            {
                d.SensorsAt = now;
                d.SensorsVersion++;
            }
            else AddEventLocked(d, ev, cfg.KeepEvents);
            // sensor readings arrive once a minute each: written with the next event, not every time
            if (!SensorTypes.Contains(type)) SaveLocked(d);
            armed = d.Armed;
            request = d.SnapshotRequest;
            name = NameOf(all, d.Id, d.Model);
        }
        if (armedChanged)
        {
            _log.LogInformation("sentry: {Name} {State} itself", name, armed ? "armed" : "disarmed");
            EmitState(device, armed, request, null);
        }
        if (alert)
        {
            // the phone's own detail stays out of the log: it is data the phone made up
            _log.LogInformation("sentry: {Type} on {Name}", type, name);
            Notify(all, type, name, now);
        }
        EventRecorded?.Invoke(ev);
        return SentryResult.Ok;
    }

    /// <summary>
    /// A banner on every panel, when Settings asks for it. Like the Work tracks alert, the screen is woken except during
    /// the night screen's hours (Settings › Display › Night), when the banner waits for the next touch instead.
    /// </summary>
    private void Notify(AgentConfig all, string type, string name, long now)
    {
        if (_push is null || !all.Sentry.NotifyPhone) return;
        var night = all.Night.Enabled && RuleEngine.InWindow($"{all.Night.Start}-{all.Night.End}", _localNow().TimeOfDay);
        var tamper = type == "tamper";
        var text = tamper ? $"{name} was moved" : $"Motion at {name}";
        _push.Emit("notify", JsonSerializer.SerializeToElement(new { title = "Sentry", text, level = tamper ? "error" : "warn", wake = !night, seconds = 10 }));
    }

    /// <summary>
    /// Checks a photo the phone sent: not empty, at most <see cref="MaxSnapshotBytes"/>, and a JPEG (it starts with the
    /// FF D8 start-of-image marker followed by another marker). Anything else is refused before it is written anywhere.
    /// </summary>
    internal static bool LooksLikeJpeg(ReadOnlySpan<byte> bytes) =>
        bytes.Length is >= 4 and <= MaxSnapshotBytes && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    /// <summary>A photo from the phone: stored (the oldest beyond the limit go), and a matching photo request is answered.</summary>
    internal SentryResult StoreSnapshot(string device, string? model, string reason, string? requestId, byte[] jpeg)
    {
        var all = _config.Get();
        var cfg = all.Sentry;
        if (!cfg.Enabled) return SentryResult.Off;
        if (!Reasons.Contains(reason) || !LooksLikeJpeg(jpeg)) return SentryResult.Invalid;
        var now = _now();
        bool armed;
        string? request;
        lock (_lock)
        {
            if (GetOrCreateLocked(device) is not { } d) return SentryResult.Full;
            d.LastSeen = now;
            d.Model = PhoneKeys.CleanModel(model) ?? d.Model;
            if (!AllowLocked(d, now, Share.Snapshots)) return SentryResult.TooMany;
            if (!RootReady() || !EnsurePrivateDir(d.Folder)) return SentryResult.Failed;
            // the name is the agent's clock and one of three fixed words: nothing the request sent
            var at = Math.Max(now, d.Snapshots.Count > 0 ? d.Snapshots[^1].At + 1 : 0);
            var file = $"{at:D13}-{reason}.jpg";
            try
            {
                using var stream = AppPaths.CreatePrivate(Path.Combine(d.Folder, file));
                stream.Write(jpeg);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("sentry: could not save a photo: {Message}", ex.Message);
                return SentryResult.Failed;
            }
            d.Snapshots.Add((file, at, reason));
            TrimSnapshotsLocked(d, cfg.KeepSnapshots);
            ExpireRequestLocked(d, now);
            if (reason == "request" && d.SnapshotRequest is not null && string.Equals(requestId, d.SnapshotRequest, StringComparison.Ordinal))
                d.SnapshotRequest = null;
            AddEventLocked(d, new SentryEvent(device, "snapshot", now, null, reason, now), cfg.KeepEvents);
            SaveLocked(d);
            armed = d.Armed;
            request = d.SnapshotRequest;
        }
        EmitState(device, armed, request, now);
        SnapshotStored?.Invoke(new SentrySnapshot(device, now, reason, jpeg));
        return SentryResult.Ok;
    }

    // ---------------------------------------------------------------- commands

    public const string Arm = "arm", Disarm = "disarm", TakeSnapshot = "snapshot";

    /// <summary>
    /// Arms, disarms or asks for a photo. <paramref name="device"/> null: every phone that runs Sentry. A named phone
    /// Sentry has not seen yet is added when <paramref name="addUnknown"/> (this computer, or the phone itself, which
    /// may arm before its service first polls); MQTT reaches only phones that already run Sentry.
    /// </summary>
    internal (IReadOnlyList<string> Devices, int Status, string? Error) Command(string action, string? device, bool addUnknown, string source)
    {
        var all = _config.Get();
        if (!all.Sentry.Enabled) return ([], StatusCodes.Status403Forbidden, "off");
        if (action is not (Arm or Disarm or TakeSnapshot)) return ([], StatusCodes.Status400BadRequest, "unknown command");
        var now = _now();
        var changed = new List<(string Id, bool Armed, string? Request, string Name)>();
        var targets = new List<string>();
        lock (_lock)
        {
            List<Device> devices;
            if (device is not null)
            {
                var d = addUnknown ? GetOrCreateLocked(device) : _devices.GetValueOrDefault(device);
                if (d is null)
                    return addUnknown && PhoneKeys.CleanDevice(device) is not null
                        ? ([], StatusCodes.Status409Conflict, "too many phones run Sentry: forget one in Settings first")
                        : ([], StatusCodes.Status404NotFound, "no such phone");
                devices = [d];
            }
            else devices = [.. _devices.Values];
            if (devices.Count == 0) return ([], StatusCodes.Status404NotFound, "no phone runs Sentry yet");
            foreach (var d in devices)
            {
                targets.Add(d.Id);
                ExpireRequestLocked(d, now);
                var before = (d.Armed, d.SnapshotRequest);
                if (action == Arm) d.Armed = true;
                else if (action == Disarm) d.Armed = false;
                else
                {
                    // a new id each time, so the phone can tell a new request from one it has answered
                    d.SnapshotRequest = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
                    d.SnapshotRequestAt = now;
                }
                // the phone's own reports older than this do not undo it (see Record), also when it changed nothing here
                if (action != TakeSnapshot) d.CommandAt = now;
                if (before == (d.Armed, d.SnapshotRequest)) continue;
                if (before.Armed != d.Armed) SaveLocked(d);
                changed.Add((d.Id, d.Armed, d.SnapshotRequest, NameOf(all, d.Id, d.Model)));
            }
        }
        foreach (var c in changed)
        {
            if (action != TakeSnapshot) _log.LogInformation("sentry: {Name} {State} ({Source})", c.Name, c.Armed ? "armed" : "disarmed", source);
            EmitState(c.Id, c.Armed, c.Request, null);
        }
        return (targets, StatusCodes.Status200OK, null);
    }

    /// <summary>
    /// A message on &lt;prefix&gt;/&lt;device&gt;/cmd (see <see cref="SentryMqtt"/>): "arm", "disarm" or "snapshot", nothing
    /// else, for a phone that runs Sentry, while commands over MQTT are on.
    /// </summary>
    internal bool MqttCommand(string device, ReadOnlySequence<byte> payload)
    {
        var cfg = _config.Get().Sentry;
        if (!cfg.Enabled || !cfg.Mqtt.Commands || payload.Length is 0 or > 16) return false;
        var text = Encoding.UTF8.GetString(payload.ToArray()).Trim();
        if (text is not (Arm or Disarm or TakeSnapshot)) return false;
        return Command(text, device, addUnknown: false, "MQTT").Status == StatusCodes.Status200OK;
    }

    /// <summary>Forgets a phone: its state, its log and its photos (Settings, this computer only).</summary>
    internal bool Forget(string device)
    {
        lock (_lock)
        {
            if (!_devices.Remove(device, out var d)) return false;
            try { if (Directory.Exists(d.Folder)) Directory.Delete(d.Folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogWarning("sentry: could not delete a phone's folder: {Message}", ex.Message); }
        }
        _log.LogInformation("sentry: a phone's log and photos were deleted");
        Forgotten?.Invoke(device);
        return true;
    }

    // ---------------------------------------------------------------- reading

    /// <summary>Every phone that runs Sentry, for the widget, Settings and remote viewing.</summary>
    public IReadOnlyList<object> Status()
    {
        var all = _config.Get();
        var now = _now();
        lock (_lock)
        {
            ApplyLimitsLocked(all.Sentry);
            return _devices.Values.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d =>
            {
                ExpireRequestLocked(d, now);
                var seen = SeenLocked(d);
                return (object)new
                {
                    device = d.Id, name = NameOf(all, d.Id, d.Model), model = d.Model, armed = all.Sentry.Enabled && d.Armed,
                    online = now - seen < OfflineAfterMs, lastSeen = seen > 0 ? seen : (long?)null, lastEvent = d.LastEvent,
                    battery = d.Battery, light = d.Light, proximity = d.Proximity, snapshotCount = d.Snapshots.Count,
                    latestSnapshotAt = d.Snapshots.Count > 0 ? d.Snapshots[^1].At : (long?)null, snapshotRequest = d.SnapshotRequest,
                };
            }).ToList();
        }
    }

    /// <summary>A phone's log (all phones' with <paramref name="device"/> null), newest first.</summary>
    public IReadOnlyList<SentryEvent> Events(string? device, int limit)
    {
        limit = Math.Clamp(limit, 1, 1000);
        var cfg = _config.Get().Sentry;
        lock (_lock)
        {
            ApplyLimitsLocked(cfg);
            IEnumerable<Device> from = device is null ? _devices.Values : _devices.TryGetValue(device, out var d) ? [d] : [];
            // each log reversed first: the sort is stable, so events of the same millisecond keep their order, newest first
            return from.SelectMany(x => Enumerable.Reverse(x.Events)).OrderByDescending(e => e.ReceivedAt).Take(limit).ToList();
        }
    }

    /// <summary>The <paramref name="n"/>th newest photo of a phone (0 = the latest; every phone's with <paramref name="device"/> null), or null.</summary>
    public SentrySnapshot? Snapshot(string? device, int n)
    {
        if (n < 0) return null;
        (string Device, string Folder, string File, long At, string Reason) pick;
        var cfg = _config.Get().Sentry;
        lock (_lock)
        {
            ApplyLimitsLocked(cfg);
            IEnumerable<Device> from = device is null ? _devices.Values : _devices.TryGetValue(device, out var d) ? [d] : [];
            var list = from.SelectMany(x => x.Snapshots.Select(s => (x.Id, x.Folder, s.File, s.At, s.Reason))).OrderByDescending(s => s.At).ToList();
            if (n >= list.Count) return null;
            pick = list[n];
        }
        try { return new SentrySnapshot(pick.Device, pick.At, pick.Reason, File.ReadAllBytes(Path.Combine(pick.Folder, pick.File))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The rule triggers sentry-motion and sentry-tamper: true for <see cref="RuleHoldMs"/> after such an alert of a phone
    /// whose id or name contains one of <paramref name="names"/> (any phone when there are none).
    /// </summary>
    internal (bool Holds, string Detail) RecentAlert(string type, string[] names)
    {
        var all = _config.Get();
        if (!all.Sentry.Enabled) return (false, "");
        var now = _now();
        lock (_lock)
        {
            foreach (var d in _devices.Values.OrderByDescending(d => type == "tamper" ? d.LastTamper : d.LastMotion))
            {
                var at = type == "tamper" ? d.LastTamper : d.LastMotion;
                if (now - at >= RuleHoldMs || now < at) continue;
                var name = NameOf(all, d.Id, d.Model);
                if (names.Length > 0 && !names.Any(n => d.Id.Equals(n, StringComparison.OrdinalIgnoreCase) || name.Contains(n, StringComparison.OrdinalIgnoreCase)))
                    continue;
                return (true, type == "tamper" ? $"{name} was moved" : $"motion at {name}");
            }
        }
        return (false, "");
    }

    /// <summary>What MQTT publishes for each phone: its state (armed, disarmed, offline) and its sensor readings.</summary>
    internal IReadOnlyList<SentryMqttView> MqttView()
    {
        var now = _now();
        lock (_lock)
            return _devices.Values.Select(d => new SentryMqttView(d.Id,
                now - SeenLocked(d) >= OfflineAfterMs ? "offline" : d.Armed ? "armed" : "disarmed", d.SensorsVersion,
                new { battery = d.Battery, light = d.Light, proximity = d.Proximity, at = d.SensorsAt > 0 ? d.SensorsAt : (long?)null })).ToList();
    }
}
