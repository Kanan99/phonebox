namespace PhoneBox.Agent;

/// <summary>
/// Sentry (Settings › General › Sentry): a paired Android phone used as a motion camera and sensor while the computer
/// runs. Off by default. The phone reads the detector's settings from <c>GET /api/sentry/state</c>; the agent keeps the
/// events and the photos, and only the parts below that say so leave this computer (MQTT, when turned on).
/// </summary>
public sealed class SentryConfig
{
    public const int DefaultSensitivity = 50, DefaultCooldownSec = 30, DefaultKeepEvents = 200, DefaultKeepSnapshots = 20;

    public bool Enabled { get; set; }
    /// <summary>1-100: how little change counts as motion. The phone maps it to its own detector's threshold.</summary>
    public int Sensitivity { get; set; } = DefaultSensitivity;
    /// <summary>5-3600: the shortest time between two motion (or two tamper) alerts of one phone; the agent enforces it too.</summary>
    public int CooldownSec { get; set; } = DefaultCooldownSec;
    public bool SnapshotOnMotion { get; set; } = true;
    /// <summary>The phone being moved while armed (its accelerometer) raises a tamper alert.</summary>
    public bool TamperAlert { get; set; } = true;
    /// <summary>"front" (default: a desk panel faces the room with its screen) or "back".</summary>
    public string Camera { get; set; } = "front";
    /// <summary>10-1000 events kept per phone, in memory and in its owner-only file.</summary>
    public int KeepEvents { get; set; } = DefaultKeepEvents;
    /// <summary>1-100 photos kept per phone, in an owner-only folder next to the settings; the oldest goes first.</summary>
    public int KeepSnapshots { get; set; } = DefaultKeepSnapshots;
    public SentryMqttConfig Mqtt { get; set; } = new();
    /// <summary>A banner on the panels for motion and tamper (the same notification a webhook's notify shows).</summary>
    public bool NotifyPhone { get; set; } = true;

    /// <summary>
    /// Fills in what a hand-edited or older file left out and keeps every number in its range. An empty number field
    /// arrives as 0, which means "the default" rather than the smallest value.
    /// </summary>
    internal static SentryConfig Normalized(SentryConfig? c)
    {
        c ??= new();
        c.Sensitivity = c.Sensitivity <= 0 ? DefaultSensitivity : Math.Min(c.Sensitivity, 100);
        c.CooldownSec = c.CooldownSec <= 0 ? DefaultCooldownSec : Math.Clamp(c.CooldownSec, 5, 3600);
        c.KeepEvents = c.KeepEvents <= 0 ? DefaultKeepEvents : Math.Clamp(c.KeepEvents, 10, 1000);
        c.KeepSnapshots = c.KeepSnapshots <= 0 ? DefaultKeepSnapshots : Math.Clamp(c.KeepSnapshots, 1, 100);
        c.Camera = string.Equals(c.Camera?.Trim(), "back", StringComparison.OrdinalIgnoreCase) ? "back" : "front";
        c.Mqtt ??= new();
        c.Mqtt.TopicPrefix = SentryMqttConfig.CleanPrefix(c.Mqtt.TopicPrefix);
        return c;
    }
}

/// <summary>
/// Sentry over MQTT, through the broker set in Settings › General › MQTT (so the same TLS and login rules apply). Both
/// directions are off by default: publishing sends the phones' state, events and photos to the broker, and commands let
/// whoever may publish to the broker arm and disarm the phones.
/// </summary>
public sealed class SentryMqttConfig
{
    public const string DefaultPrefix = "phonebox/sentry";
    /// <summary>
    /// The longest prefix: the longest topic is &lt;prefix&gt;/&lt;device&gt;/snapshot, a device id has at most 32
    /// characters, and the topics stay within 200.
    /// </summary>
    public const int MaxPrefix = 150;

    public bool Publish { get; set; }
    public string TopicPrefix { get; set; } = DefaultPrefix;
    /// <summary>Off by default: a retained photo stays on the broker for every later subscriber.</summary>
    public bool RetainSnapshot { get; set; }
    /// <summary>Subscribe to &lt;prefix&gt;/&lt;device&gt;/cmd (arm, disarm, snapshot).</summary>
    public bool Commands { get; set; }

    /// <summary>
    /// A usable prefix, or the default: trimmed (also of slashes at either end), no wildcard, no empty level, no control
    /// character, not one of the broker's own ($SYS…), and short enough for the longest topic. The device id and the
    /// last level are added by the agent, so whatever is saved here cannot make a topic that reaches further.
    /// </summary>
    internal static string CleanPrefix(string? prefix)
    {
        var p = (prefix ?? "").Trim().Trim('/');
        if (p.Length is 0 or > MaxPrefix || p.StartsWith('$') || p.Split('/').Any(level => level.Length == 0)
            || p.Any(ch => char.IsControl(ch) || ch is '+' or '#' or '\0'))
            return DefaultPrefix;
        return p;
    }
}
