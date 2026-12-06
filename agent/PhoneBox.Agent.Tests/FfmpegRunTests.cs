using PhoneBox.Agent;
using Xunit;

/// <summary>Camera widget: the camera's address (and its password) reaches ffmpeg on its standard input, never on its command line.</summary>
public sealed class FfmpegRunTests : IDisposable
{
    private const string Url = "rtsp://admin:s3cret@192.168.1.20:554/stream1";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"phonebox-ffmpeg-{Guid.NewGuid():N}");

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { } }

    private static CameraSource Cam(string url = Url, string transport = "tcp") => new() { Id = "cam000001", Name = "Door", Url = url, Transport = transport };

    [Fact]
    public void NoArgumentCarriesTheAddressOrItsPassword()
    {
        var args = FfmpegRun.Arguments(5);
        foreach (var secret in new[] { "admin", "s3cret", "192.168.1.20", "rtsp://" })
            Assert.DoesNotContain(args, a => a.Contains(secret, StringComparison.OrdinalIgnoreCase));
        // the playlist comes on standard input, and what it may open is restricted (no local files)
        Assert.Equal("pipe:0", args[Array.IndexOf(args, "-i") + 1]);
        Assert.Equal("concat", args[Array.IndexOf(args, "-f") + 1]);
        Assert.Contains("-nostdin", args);
        var whitelist = args[Array.IndexOf(args, "-protocol_whitelist") + 1];
        Assert.Equal(FfmpegRun.InputProtocols, whitelist);
        Assert.DoesNotContain("file", whitelist.Split(','));
    }

    [Fact]
    public void ThePlaylistQuotesTheAddressAndCarriesTheTransport()
    {
        // a quote in a password must not end the entry
        Assert.Equal("ffconcat version 1.0\nfile 'rtsp://u:it'\\''s@cam/live'\noption rtsp_transport udp\noption protocol_whitelist " + FfmpegRun.CameraProtocols + "\n",
            FfmpegRun.Playlist(Cam("rtsp://u:it's@cam/live", "udp"), entryOptions: true));
        // rtsps is TLS, which needs TCP; the camera itself may open neither files nor pipes
        var tls = FfmpegRun.Playlist(Cam("rtsps://cam/live", "udp"), entryOptions: true);
        Assert.Contains("option rtsp_transport tcp\n", tls);
        var cameraWhitelist = tls.Split('\n').Single(l => l.StartsWith("option protocol_whitelist ", StringComparison.Ordinal))["option protocol_whitelist ".Length..].Split(',');
        Assert.DoesNotContain("file", cameraWhitelist);
        Assert.DoesNotContain("pipe", cameraWhitelist);
        // ffmpeg before 5.0 rejects per-entry options: the entry alone
        Assert.Equal("ffconcat version 1.0\nfile 'rtsp://cam/live'\n", FfmpegRun.Playlist(Cam("rtsp://cam/live"), entryOptions: false));
        // an address without a password goes the same way (a query can hold a key too)
        Assert.Contains("file 'rtsp://192.168.1.20/live'\n", FfmpegRun.Playlist(Cam("rtsp://192.168.1.20/live"), entryOptions: true));
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("concat:a.ts|b.ts")]
    [InlineData("rtsp://cam/live'\nfile 'file:/etc/passwd")]
    public void OnlyAnRtspAddressOnOneLineIsHandedOver(string url)
    {
        Assert.Throws<ArgumentException>(() => FfmpegRun.Playlist(Cam(url), entryOptions: true));
        // refused before any ffmpeg starts (this one doesn't exist, which would be a different error)
        Assert.Throws<ArgumentException>(() => FfmpegRun.Start(Path.Combine(_dir, "no-such-ffmpeg"), Cam(url), true, _ => { }));
    }

    /// <summary>A stand-in for ffmpeg: notes its arguments and its standard input, then prints a picture and waits.</summary>
    private string FakeFfmpeg(string body)
    {
        Directory.CreateDirectory(_dir);
        var sh = Path.Combine(_dir, "ffmpeg");
        File.WriteAllText(sh, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(sh, (UnixFileMode)0b111_000_000);
        return sh;
    }

    private static void WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) Thread.Sleep(25);
        Assert.True(condition());
    }

    [Fact]
    public void ThePlaylistArrivesOnStandardInputWhichIsThenClosed()
    {
        if (OperatingSystem.IsWindows()) return; // the stand-in is a shell script
        var ffmpeg = FakeFfmpeg(string.Join("\n",
            "echo \"$*\" > \"$(dirname \"$0\")/args.log\"",
            // cat returns only at the end of the input: the picture proves the input was closed
            "cat > \"$(dirname \"$0\")/stdin.log\"",
            "printf '\\377\\330xx\\377\\331'",
            "sleep 30"));
        var frames = 0;
        using (var run = FfmpegRun.Start(ffmpeg, Cam(), entryOptions: true, _ => Interlocked.Increment(ref frames)))
        {
            WaitFor(() => frames == 1);
            Assert.Equal(FfmpegRun.Playlist(Cam(), entryOptions: true), File.ReadAllText(Path.Combine(_dir, "stdin.log")));
            Assert.DoesNotContain("s3cret", File.ReadAllText(Path.Combine(_dir, "args.log")));
            Assert.False(run.HasEnded);
        }
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.ffconcat", SearchOption.AllDirectories)); // nothing on disk
    }

    [Fact]
    public void AnFfmpegThatEndsWithoutReadingItsInputIsJustAnEndedRun()
    {
        if (OperatingSystem.IsWindows()) return;
        // and one that rejects the options says so, even with more lines after it
        var ffmpeg = FakeFfmpeg(string.Join("\n",
            "echo \"[concat @ 0x1] Line 3: unknown keyword 'option'\" >&2",
            "echo 'Error opening input: Invalid data found when processing input' >&2",
            "echo 'Error opening input file pipe:0.' >&2",
            "echo 'Error opening input files: Invalid data found when processing input' >&2",
            "exit 1"));
        using var run = FfmpegRun.Start(ffmpeg, Cam(), entryOptions: true, _ => { });
        WaitFor(() => run.HasEnded);
        Assert.True(run.RejectedEntryOptions);
        Assert.Equal("no-picture", CameraFeeds.Classify(run.LastError));
    }

    [Theory]
    [InlineData("ffmpeg version 4.4.2-0ubuntu0.22.04.1\nlibavutil      56. 70.100 / 56. 70.100\nlibavformat    58. 76.100 / 58. 76.100\n", false)]
    [InlineData("ffmpeg version 5.1.6-0+deb12u1\nlibavformat    59. 27.100 / 59. 27.100\n", true)]
    [InlineData("ffmpeg version N-118000-g1234567\nlibavformat    61.  9.100 / 61.  9.100\n", true)]
    [InlineData("something else", null)]
    public void PerEntryOptionsNeedFfmpegFive(string version, bool? reads) => Assert.Equal(reads, ConcatSupport.FromVersion(version));

    [Fact]
    public void AnAnswerIsKeptButAFailedQuestionOnlyBriefly()
    {
        long now = 0;
        var asked = 0;
        string? answer = null; // the first question fails (times out, say)
        var concat = new ConcatSupport(_ => { asked++; return answer; }, () => now, work => work());
        Assert.True(concat.Known("ffmpeg"));       // a guess: the current syntax
        now += ConcatSupport.GuessMs - 1;
        Assert.True(concat.Known("ffmpeg"));
        Assert.Equal(1, asked);
        answer = "libavformat    58. 76.100 / 58. 76.100";
        now += 1;                                  // the guess has run out: asked again, and an old ffmpeg is found
        Assert.False(concat.Known("ffmpeg"));
        now += 100 * ConcatSupport.GuessMs;
        Assert.False(concat.Known("ffmpeg"));
        Assert.Equal(2, asked);                    // a real answer stays
    }

    [Fact]
    public void AnFfmpegThatRejectsTheOptionsIsRemembered()
    {
        var concat = new ConcatSupport(_ => "libavformat    60. 16.100 / 60. 16.100", () => 0, work => work());
        Assert.True(concat.Known("ffmpeg"));
        concat.RejectsEntryOptions("ffmpeg");
        Assert.False(concat.Known("ffmpeg"));
    }

    [Fact]
    public void OneQuestionAtATimeAndNoAnswerUntilItIsBack()
    {
        Action? pending = null;
        var asked = 0;
        var concat = new ConcatSupport(_ => { asked++; return "libavformat    60. 16.100 / 60. 16.100"; }, () => 0, work => pending = work);
        Assert.Null(concat.Known("ffmpeg"));
        Assert.Null(concat.Known("ffmpeg"));
        Assert.Equal(0, asked);
        pending!();
        Assert.True(concat.Known("ffmpeg"));
        Assert.Equal(1, asked);
    }
}
