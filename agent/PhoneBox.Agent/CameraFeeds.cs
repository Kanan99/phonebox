using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>IP cameras for the Camera widget (Settings › General › Cameras). The addresses carry the cameras'
/// passwords, so they stay on this computer: the phone only ever gets the picture.</summary>
public sealed class CameraConfig
{
    /// <summary>Full path of ffmpeg; empty = look for it in PATH.</summary>
    public string Ffmpeg { get; set; } = "";
    public List<CameraSource> Sources { get; set; } = [];
}

public sealed class CameraSource
{
    /// <summary>Random, not derived from the name: widgets point at it, and a renamed camera must keep its widgets.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>rtsp:// or rtsps:// only, usually with user:password@ in it.</summary>
    public string Url { get; set; } = "";
    /// <summary>"tcp" (default, works through most networks) or "udp" (for cameras that only stream over UDP).</summary>
    public string Transport { get; set; } = "tcp";
    /// <summary>Pictures a second the phone gets (1 to <see cref="CameraFeeds.MaxFps"/>): smoother costs more CPU and bandwidth.</summary>
    public int Fps { get; set; } = CameraFeeds.DefaultFps;
}

/// <summary>
/// The pictures of the cameras the panel shows. One ffmpeg per camera turns its RTSP stream into a couple of JPEG frames a
/// second and only the latest is kept. A camera is pulled only while a widget on an enabled page asks for it, and stops
/// a few seconds after the last request. ffmpeg's own messages can contain the address (and with it the password), so
/// they never reach the phone: it gets one of a few fixed states, and the log gets a masked line.
/// </summary>
public sealed partial class CameraFeeds : IDisposable
{
    public const string WidgetType = "camera";
    public const int MaxCameras = 8;
    /// <summary>At most this many cameras are pulled at the same time (each one is a decoder running on this computer).</summary>
    public const int MaxRunning = 4;
    /// <summary>Pictures a second ffmpeg produces for a camera unless its settings say otherwise, and the most it may ask for.</summary>
    public const int DefaultFps = 5, MaxFps = 10;
    internal const long KeepMs = 10_000;      // a camera stops this long after the last request
    internal const long StallMs = 20_000;     // no frame for this long: ffmpeg is restarted
    internal const long FreshMs = 5_000;      // an older frame isn't shown as live
    internal const long MaxBackoffMs = 60_000;

    /// <summary>Starts ffmpeg for a camera; frames go to the callback. Replaceable so the tests never start a process.</summary>
    /// <param name="entryOptions">Whether this ffmpeg reads per-entry options in a concat playlist (see <see cref="ConcatSupport"/>).</param>
    internal delegate ICameraRun Launcher(string ffmpeg, CameraSource source, bool entryOptions, Action<byte[]> onFrame);

    private readonly ConfigStore _config;
    private readonly ILogger<CameraFeeds> _log;
    private readonly Launcher _launch;
    private readonly Func<long> _now;
    private readonly Func<string?> _findFfmpeg;
    private readonly ConcatSupport _concat;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Feed> _feeds = new(StringComparer.Ordinal);
    private readonly System.Threading.Timer _timer;
    private bool _disposed;

    public CameraFeeds(ConfigStore config, ILogger<CameraFeeds> log) : this(config, log, null, null, null) { }

    internal CameraFeeds(ConfigStore config, ILogger<CameraFeeds> log, Launcher? launch, Func<long>? now, Func<string?>? findFfmpeg, bool timer = true,
        ConcatSupport? concat = null)
    {
        _config = config;
        _log = log;
        _launch = launch ?? FfmpegRun.Start;
        _now = now ?? (() => Environment.TickCount64);
        _concat = concat ?? new ConcatSupport(FfmpegRun.ReadVersion, _now);
        _findFfmpeg = findFfmpeg ?? (() => FindFfmpeg(_config.Get().Cameras.Ffmpeg));
        _timer = new System.Threading.Timer(_ => { try { Tick(); } catch (Exception ex) { _log.LogDebug("camera: {Msg}", ex.Message); } }, null,
            timer ? 1000 : Timeout.Infinite, timer ? 1000 : Timeout.Infinite);
    }

    private sealed class Feed(CameraSource source)
    {
        public CameraSource Source = source;
        public ICameraRun? Run;
        /// <summary>The ffmpeg the run was started with.</summary>
        public string? Ffmpeg;
        public byte[]? Frame;
        public long FrameAt, StartedAt, WantedUntil, RetryAt, Backoff;
        /// <summary>Which start the running ffmpeg is: a stopped one's last buffered frame mustn't count for the next.</summary>
        public int Generation;
        /// <summary>Counts the pictures, so a panel that already has the latest one isn't sent it again.</summary>
        public long FrameSeq;
        /// <summary>The last picture each asker (phone + widget) got.</summary>
        public readonly Dictionary<string, long> Served = new(StringComparer.Ordinal);
        public bool GotFrame;
        public string State = "starting";
    }

    /// <summary>
    /// The latest picture for the Camera widget the phone names ("pageId/widgetId"). 200 with a JPEG, or a status with one
    /// of the states the panel shows: "unknown" (no such widget on an enabled page), "pick" (no camera chosen, or it was
    /// removed), "starting", "no-ffmpeg", "unreachable", "login", "no-picture", "busy" (too many cameras at once).
    /// </summary>
    /// <param name="fresh">The widget shows no picture (it was hidden, or a download failed): send the latest one even if
    /// this widget was sent it before.</param>
    public (int Status, byte[]? Jpeg, string State) Frame(string? deviceId, string? widgetKey, bool fresh = false)
    {
        var now = _now();
        lock (_gate)
        {
            var cfg = _config.Get();
            if (PanelWidgets.Find(cfg, deviceId, widgetKey, WidgetType) is not { } widget) return (404, null, "unknown");
            var id = widget.Str("camera");
            if (string.IsNullOrEmpty(id) || cfg.Cameras.Sources.FirstOrDefault(s => s.Id == id) is not { } source) return (404, null, "pick");
            if (_disposed) return (503, null, "starting");
            if (!_feeds.TryGetValue(id, out var feed))
            {
                if (_feeds.Count >= MaxRunning) return (503, null, "busy");
                _feeds[id] = feed = new Feed(source);
            }
            feed.WantedUntil = now + KeepMs;
            if (feed.Run is null && now >= feed.RetryAt) StartLocked(feed, now);
            if (feed.Frame is { } jpeg && now - feed.FrameAt <= FreshMs)
            {
                // this phone's widget already has this picture: 204, nothing to download or decode again
                var asker = (deviceId ?? "") + "\n" + widgetKey;
                if (!fresh && feed.Served.TryGetValue(asker, out var had) && had == feed.FrameSeq) return (204, null, "live");
                if (feed.Served.Count > 64) feed.Served.Clear(); // a few phones and widgets at most; never grows without bound
                feed.Served[asker] = feed.FrameSeq;
                return (200, jpeg, "live");
            }
            return (503, null, feed.State);
        }
    }

    /// <summary>The settings were saved: a camera whose address changed starts again, a removed one stops.</summary>
    public void SettingsSaved()
    {
        var sources = _config.Get().Cameras.Sources.ToDictionary(s => s.Id, StringComparer.Ordinal);
        List<ICameraRun> stop = [];
        lock (_gate)
        {
            foreach (var (id, feed) in _feeds.ToList())
            {
                if (sources.TryGetValue(id, out var now) && now.Url == feed.Source.Url && now.Transport == feed.Source.Transport && now.Fps == feed.Source.Fps) { feed.Source = now; continue; }
                if (feed.Run is not null) stop.Add(feed.Run);
                _feeds.Remove(id);
            }
        }
        foreach (var run in stop) run.Dispose();
    }

    /// <summary>Once a second: stops cameras nobody asks for, restarts a stalled or ended ffmpeg (with a growing pause).</summary>
    internal void Tick()
    {
        var now = _now();
        List<ICameraRun> stop = [];
        lock (_gate)
        {
            foreach (var (id, feed) in _feeds.ToList())
            {
                if (now >= feed.WantedUntil)
                {
                    if (feed.Run is not null) { stop.Add(feed.Run); _log.LogInformation("camera {Name}: stopped (not on screen)", feed.Source.Name); }
                    _feeds.Remove(id);
                    continue;
                }
                if (feed.Run is { } run)
                {
                    var ended = run.HasEnded;
                    var stalled = now - (feed.GotFrame ? feed.FrameAt : feed.StartedAt) > StallMs;
                    if (!ended && !stalled) continue;
                    // ffmpeg can wait on an unreachable camera for a long time without a word (and a timeout option
                    // isn't usable: its meaning changed between ffmpeg versions), so silence before any picture counts
                    // as unreachable
                    feed.State = run.LastError is { } said ? Classify(said) : feed.GotFrame ? "no-picture" : "unreachable";
                    // an ffmpeg the version check misjudged (a build that reports a newer library than it has): the
                    // next start leaves the per-entry options out
                    if (feed.Ffmpeg is { } used && run.RejectedEntryOptions)
                        _concat.RejectsEntryOptions(used);
                    _log.LogInformation("camera {Name}: {What} ({Detail})", feed.Source.Name, ended ? "ffmpeg ended" : "no picture for a while",
                        Mask(run.LastError ?? "", feed.Source.Url));
                    stop.Add(run);
                    feed.Run = null;
                    feed.Generation++;
                    feed.Frame = null;
                    feed.Backoff = Math.Min(MaxBackoffMs, feed.Backoff == 0 ? 2000 : feed.Backoff * 2);
                    feed.RetryAt = now + feed.Backoff;
                }
                else if (now >= feed.RetryAt) StartLocked(feed, now);
            }
        }
        foreach (var r in stop) r.Dispose();
    }

    private void StartLocked(Feed feed, long now)
    {
        var ffmpeg = _findFfmpeg();
        if (ffmpeg is null) { feed.State = "no-ffmpeg"; feed.RetryAt = now + 10_000; return; }
        // asking ffmpeg its version takes a process run: it happens in the background, and the camera starts on the next
        // request or tick once the answer is in, instead of holding the lock (and every other camera) meanwhile
        if (_concat.Known(ffmpeg) is not { } entryOptions)
        {
            if (feed.State != "no-picture" && feed.State != "unreachable" && feed.State != "login") feed.State = "starting";
            return;
        }
        try
        {
            feed.StartedAt = now;
            if (feed.State != "no-picture" && feed.State != "unreachable" && feed.State != "login") feed.State = "starting";
            var f = feed;
            var generation = ++feed.Generation;
            feed.GotFrame = false;
            feed.Ffmpeg = ffmpeg;
            feed.Run = _launch(ffmpeg, feed.Source, entryOptions, jpeg =>
            {
                lock (_gate)
                {
                    if (f.Generation != generation || f.Run is null) return; // from an ffmpeg that was stopped since
                    f.Frame = jpeg; f.FrameAt = _now(); f.FrameSeq++; f.GotFrame = true; f.State = "live"; f.Backoff = 0;
                }
            });
            _log.LogInformation("camera {Name}: started", feed.Source.Name);
        }
        catch (Exception ex)
        {
            feed.Run = null;
            feed.State = "no-ffmpeg";
            feed.RetryAt = now + 10_000;
            _log.LogWarning("camera {Name}: cannot start ffmpeg: {Msg}", feed.Source.Name, ex.Message);
        }
    }

    /// <summary>ffmpeg's last words, as one of the states the phone shows; the text itself never leaves this class.</summary>
    internal static string Classify(string? error)
    {
        var e = (error ?? "").ToLowerInvariant();
        // not a bare "401": ffmpeg's text has pointers and the address in it ([rtsp @ 0x55d4401a2b0c], :5401, /stream401)
        if (e.Contains("unauthorized") || e.Contains("authorization failed") || e.Contains("403 forbidden")) return "login";
        if (e.Contains("connection refused") || e.Contains("timed out") || e.Contains("no route to host") || e.Contains("unreachable")
            || e.Contains("could not resolve") || e.Contains("name or service not known") || e.Contains("no such host") || e.Contains("failed to resolve")
            || e.Contains("connection reset") || e.Contains("i/o error") || e.Contains("error number -138")) return "unreachable";
        return "no-picture";
    }

    /// <summary>A line for the log with the address and any password in it hidden.</summary>
    internal static string Mask(string text, string url)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (!string.IsNullOrEmpty(url)) text = text.Replace(url, "<camera>", StringComparison.OrdinalIgnoreCase);
        // secrets first: a host that happens to be a word like "token" mustn't break "token=" before it is hidden
        text = UserInfo().Replace(text, "://***@");
        text = SecretParam().Replace(text, m => m.Groups[1].Value + "***");
        // ffmpeg also names the host on its own ("Connection to tcp://10.0.0.9:554 failed"); a very short host could
        // match inside other words, so only from 3 characters on
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Length >= 3) text = text.Replace(u.Host, "<host>", StringComparison.OrdinalIgnoreCase);
        return text.Length > 300 ? text[..300] : text;
    }

    [GeneratedRegex(@"://[^/\s@?#]*@")]
    private static partial Regex UserInfo();
    [GeneratedRegex(@"((?:pass(?:word)?|pwd|token|key|auth|secret)=)[^&\s]*", RegexOptions.IgnoreCase)]
    private static partial Regex SecretParam();

    /// <summary>The ffmpeg to run: the path from the settings if it exists, otherwise the first one in PATH.</summary>
    internal static string? FindFfmpeg(string? configured)
    {
        var p = (configured ?? "").Trim().Trim('"');
        if (p.Length > 0) return File.Exists(p) ? p : null;
        return ToolProcess.Find("ffmpeg");
    }

    /// <summary>Whether an address may be handed to ffmpeg: only RTSP, so a pasted file:, concat: or http: input is refused.</summary>
    internal static bool ValidUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "rtsp" || u.Scheme == "rtsps") && !string.IsNullOrEmpty(u.Host);

    public void Dispose()
    {
        List<ICameraRun> stop;
        lock (_gate)
        {
            _disposed = true;
            stop = _feeds.Values.Select(f => f.Run).OfType<ICameraRun>().ToList();
            _feeds.Clear();
        }
        _timer.Dispose();
        foreach (var r in stop) r.Dispose();
    }
}

/// <summary>A running camera decoder (ffmpeg, or a fake in the tests).</summary>
internal interface ICameraRun : IDisposable
{
    bool HasEnded { get; }
    /// <summary>The last thing it reported (raw: may contain the address), or null.</summary>
    string? LastError { get; }
    /// <summary>ffmpeg refused the per-entry options of its playlist (it is older than it said).</summary>
    bool RejectedEntryOptions => false;
}

/// <summary>Splits a byte stream of back-to-back JPEGs (ffmpeg's image2pipe output) into single images.</summary>
internal sealed class JpegSplitter(Action<byte[]> onFrame, int maxBytes = JpegSplitter.DefaultMax)
{
    public const int DefaultMax = 4 * 1024 * 1024;
    private byte[] _buf = new byte[Math.Min(64 * 1024, maxBytes)];
    private int _len;

    public void Push(ReadOnlySpan<byte> data)
    {
        // an image that never ends within the limit: start over (and a single read larger than the limit is skipped)
        if (_len + data.Length > maxBytes) { _len = 0; if (data.Length > maxBytes) return; }
        if (_len + data.Length > _buf.Length) Array.Resize(ref _buf, Math.Min(maxBytes, Math.Max(_buf.Length * 2, _len + data.Length)));
        data.CopyTo(_buf.AsSpan(_len));
        _len += data.Length;
        Drain();
    }

    private void Drain()
    {
        while (true)
        {
            var span = _buf.AsSpan(0, _len);
            var start = span.IndexOf([(byte)0xFF, (byte)0xD8]);
            if (start < 0) { _len = _len > 0 && _buf[_len - 1] == 0xFF ? Keep(_len - 1) : 0; return; }
            if (start > 0) { _len = Keep(start); continue; }
            // inside a JPEG, 0xFF in the data is followed by 0x00, so the first FF D9 after the start ends the image
            var end = span[2..].IndexOf([(byte)0xFF, (byte)0xD9]);
            if (end < 0) return;
            var size = end + 4;
            onFrame(span[..size].ToArray());
            _len = Keep(size);
        }
    }

    private int Keep(int from)
    {
        var rest = _len - from;
        Buffer.BlockCopy(_buf, from, _buf, 0, rest);
        return rest;
    }
}

/// <summary>
/// ffmpeg pulling one camera: RTSP in, a couple of JPEG frames a second on stdout, scaled to at most 1280 wide.
/// The address never goes on ffmpeg's command line: on macOS and Linux every user of the computer can read a process's
/// arguments (ps, /proc/&lt;pid&gt;/cmdline), and the address usually carries the camera's password. ffmpeg reads it from
/// its standard input instead, as a one-entry playlist for its concat demuxer. Not from a file: a snap ffmpeg may not
/// read hidden folders such as ~/.config, and nothing is left on disk if the agent is killed.
/// </summary>
internal sealed class FfmpegRun : ICameraRun
{
    /// <summary>What the playlist may open: standard input, then the camera.</summary>
    internal const string InputProtocols = "pipe,rtsp,rtsps,tcp,udp,tls,rtp,crypto";
    /// <summary>What the camera's entry may open: everything above but a pipe.</summary>
    internal const string CameraProtocols = "rtsp,rtsps,tcp,udp,tls,rtp,crypto";

    private readonly Process _p;
    private readonly Queue<string> _errors = new();
    private volatile bool _disposed, _rejectedEntryOptions;
    private Task _stdout = Task.CompletedTask, _stderr = Task.CompletedTask;

    private FfmpegRun(Process p) => _p = p;

    /// <summary>Only once both pipes are read to the end, so the last error line is in before the run counts as over.</summary>
    public bool HasEnded => _disposed || (_stdout.IsCompleted && _stderr.IsCompleted);
    public string? LastError { get { lock (_errors) return _errors.Count == 0 ? null : string.Join(" | ", _errors); } }
    public bool RejectedEntryOptions => _rejectedEntryOptions;

    /// <param name="entryOptions">Whether this ffmpeg reads per-entry options (5.0 and later, see <see cref="ConcatSupport"/>).</param>
    public static FfmpegRun Start(string ffmpeg, CameraSource source, bool entryOptions, Action<byte[]> onFrame)
    {
        var playlist = Playlist(source, entryOptions); // refuses an address that isn't RTSP before anything starts
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            // no byte order mark: ffmpeg would take it for part of the first keyword
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in Arguments(source.Fps)) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
        if (OperatingSystem.IsWindows()) JobObject.Track(p); // ends with the agent, even if the agent is killed
        var run = new FfmpegRun(p);
        // ffmpeg reads the playlist to its end before it opens the camera, so the input is closed right after it. Off the
        // caller's thread: a write can wait on the pipe, and it lasts at most as long as the run (Dispose kills ffmpeg,
        // which breaks the pipe); an ffmpeg that ended first breaks it too, and then its own messages say why
        _ = Task.Run(async () =>
        {
            try { await p.StandardInput.WriteAsync(playlist); await p.StandardInput.FlushAsync(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally { try { p.StandardInput.Close(); } catch { } }
        });
        run._stdout = Task.Run(async () =>
        {
            var split = new JpegSplitter(onFrame);
            var buf = new byte[64 * 1024];
            try
            {
                int n;
                while ((n = await p.StandardOutput.BaseStream.ReadAsync(buf)) > 0) split.Push(buf.AsSpan(0, n));
            }
            catch { }
        });
        // drained all the time: ffmpeg blocks once a full pipe isn't read
        run._stderr = Task.Run(async () =>
        {
            try
            {
                while (await p.StandardError.ReadLineAsync() is { } line)
                {
                    if (line.Length == 0) continue;
                    // seen here, not in LastError: the lines that follow it would push it out of the last three
                    if (line.Contains("unknown keyword 'option'", StringComparison.Ordinal)) run._rejectedEntryOptions = true;
                    // kept whole (an address is at most 2048 characters): cutting it before Mask could leave half a password
                    lock (run._errors) { run._errors.Enqueue(line.Length > 8192 ? line[..8192] : line); while (run._errors.Count > 3) run._errors.Dequeue(); }
                }
            }
            catch { }
        });
        return run;
    }

    /// <summary>ffmpeg's arguments: the playlist comes on standard input, so there is no address and no password here.</summary>
    internal static string[] Arguments(int fps) =>
    [
        // -nostdin: ffmpeg must not take the playlist for keyboard commands (q quits)
        "-hide_banner", "-nostdin", "-loglevel", "error",
        // the whitelist keeps what the input opens to standard input and RTSP (with what RTSP runs on), and -safe 0 is
        // what allows an rtsp:// entry at all
        "-f", "concat", "-safe", "0", "-protocol_whitelist", InputProtocols, "-i", "pipe:0",
        "-an", "-sn", "-dn", "-vf", $"fps={Math.Clamp(fps, 1, CameraFeeds.MaxFps)},scale='min(1280,iw)':-2",
        "-f", "image2pipe", "-c:v", "mjpeg", "-q:v", "6", "pipe:1",
    ];

    /// <summary>
    /// The concat playlist that names the camera. The transport and a whitelist for the camera alone are per-entry options,
    /// which ffmpeg reads from 5.0 on and rejects before. An older ffmpeg gets the entry alone and picks the transport itself
    /// (UDP first, then TCP when no packets come): the address must stay off its command line all the same.
    /// </summary>
    internal static string Playlist(CameraSource source, bool entryOptions)
    {
        // the entry is the address itself, so only an RTSP address is ever opened; a line break would end the quoted
        // entry and start a directive of its own
        if (!CameraFeeds.ValidUrl(source.Url) || source.Url.Any(char.IsControl)) throw new ArgumentException("not an RTSP address");
        var text = new System.Text.StringBuilder("ffconcat version 1.0\n");
        // inside single quotes everything is literal, so a quote in the address (a password can have one) closes the
        // quotes, adds an escaped quote and opens them again
        text.Append("file '").Append(source.Url.Replace("'", @"'\''")).Append("'\n");
        if (entryOptions)
        {
            // rtsps is TLS, which needs TCP
            var transport = source.Transport == "udp" && !source.Url.StartsWith("rtsps:", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
            text.Append("option rtsp_transport ").Append(transport).Append('\n');
            text.Append("option protocol_whitelist ").Append(CameraProtocols).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>What <c>ffmpeg -version</c> prints, or null when it doesn't run, fails or takes too long.</summary>
    internal static string? ReadVersion(string ffmpeg)
    {
        try
        {
            var r = ToolProcess.RunAsync(new ProcessStartInfo(ffmpeg) { ArgumentList = { "-hide_banner", "-version" } }, TimeSpan.FromSeconds(10), CancellationToken.None)
                .GetAwaiter().GetResult();
            return r.ExitCode == 0 ? r.Output : null;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        _disposed = true;
        try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); } catch { }
        _p.Dispose();
    }
}

/// <summary>
/// Which playlist an ffmpeg understands: per-entry options (the transport, the camera's whitelist) came with ffmpeg 5.0
/// (libavformat 59), and an older one rejects the whole playlist over them. Asked once per ffmpeg (and again when the
/// file changes, after an update) with <c>ffmpeg -version</c>, in the background.
/// </summary>
internal sealed class ConcatSupport(Func<string, string?> readVersion, Func<long> now, Action<Action>? background = null)
{
    /// <summary>How long a guess stands when the version could not be read, before ffmpeg is asked again.</summary>
    internal const long GuessMs = 60_000;

    private readonly Action<Action> _background = background ?? (work => Task.Run(work));
    private readonly Dictionary<(string Path, DateTime Changed), (bool Reads, long Until)> _known = [];
    private readonly HashSet<string> _asking = new(StringComparer.Ordinal);

    /// <summary>The answer for this ffmpeg, or null while it is being asked (the question starts here if needed).</summary>
    public bool? Known(string ffmpeg)
    {
        var key = Key(ffmpeg);
        lock (_known)
        {
            if (Valid(key) is { } reads) return reads;
            if (!_asking.Add(ffmpeg)) return null;
        }
        _background(() =>
        {
            try { Ask(ffmpeg); }
            finally { lock (_known) _asking.Remove(ffmpeg); }
        });
        lock (_known) return Valid(key);
    }

    /// <summary>Asks ffmpeg its version and keeps the answer; an ffmpeg that can't say gets the current syntax for a while.</summary>
    internal bool Ask(string ffmpeg)
    {
        var key = Key(ffmpeg);
        var said = readVersion(ffmpeg) is { } output ? FromVersion(output) : null;
        // a failed or timed-out question is not an answer: kept only briefly, so an old ffmpeg that was slow once
        // isn't handed options it rejects for as long as the agent runs
        lock (_known) _known[key] = (said ?? true, said is null ? now() + GuessMs : long.MaxValue);
        return said ?? true;
    }

    /// <summary>ffmpeg rejected the options after all: leave them out for this ffmpeg from now on.</summary>
    public void RejectsEntryOptions(string ffmpeg)
    {
        lock (_known) _known[Key(ffmpeg)] = (false, long.MaxValue);
    }

    /// <summary>From what <c>ffmpeg -version</c> printed; null when it names no libavformat.</summary>
    internal static bool? FromVersion(string versionOutput)
    {
        // the library versions are printed the same way by every build (release, git snapshot, distribution package)
        var m = Regex.Match(versionOutput, @"^libavformat\s+(\d+)\.", RegexOptions.Multiline);
        return m.Success ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) >= 59 : null;
    }

    private bool? Valid((string, DateTime) key) => _known.TryGetValue(key, out var k) && now() < k.Until ? k.Reads : null;

    private static (string, DateTime) Key(string ffmpeg)
    {
        try { return (ffmpeg, File.GetLastWriteTimeUtc(ffmpeg)); } catch { return (ffmpeg, default); }
    }
}
