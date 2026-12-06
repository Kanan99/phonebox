using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The Sentry endpoints behind the agent's real request gate, on real sockets, the way Program.cs sets them up: the local
/// HTTP port, the USB tunnel and the Wi-Fi port (both TLS). Who may do what is decided by the port and the key: this
/// computer (local key), a phone (the USB key, or its own Wi-Fi key), never the webhook key or the old shared key.
/// </summary>
public sealed class SentryGateTests : IAsyncLifetime
{
    private const string UsbKey = "usb-key-0123456789abcdef0123456789abcdef";
    private const string SharedKey = "wifi-key-0123456789abcdef0123456789abcdef";
    private const string WebhookKey = "hook-key-0123456789abcdef0123456789abcdef";
    private const string WifiPhone = "wifiPhone1", UsbPhone = "usbPhone2", OtherPhone = "otherPhone3";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pb-sentry-gate-" + Guid.NewGuid().ToString("N"));
    private readonly string _config;
    private readonly ConfigStore _store;
    private readonly PushStore _push;
    private readonly PhoneKeys _phones;
    private readonly string _phoneKey;
    private SentryService? _sentry;
    private WebApplication? _app;
    private X509Certificate2? _cert;
    private HttpClient? _http;
    private LocalAuth? _auth;
    private int _local, _usbPort, _wifi, _stamp;
    private string LocalKey => LocalAuth.ReadKey(_auth!.KeyFile)!;

    public SentryGateTests()
    {
        Directory.CreateDirectory(_root);
        _config = Path.Combine(_root, "config.json");
        _store = new ConfigStore(_config);
        WriteConfig(enabled: true);
        _push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_root, "data.json"));
        _phones = new PhoneKeys(_root);
        _phones.SettingsSaved(_store.Get().Lan);
        _phoneKey = _phones.Issue(WifiPhone, "Pixel", "code", PhoneKeys.Replace.None)!.Value.Key;
    }

    private void WriteConfig(bool enabled, string sentryExtra = "")
    {
        File.WriteAllText(_config, "{\"lan\":{\"enabled\":true,\"token\":\"" + SharedKey + "\",\"webhookToken\":\"" + WebhookKey
            + "\",\"acceptSharedKey\":true},\"sentry\":{\"enabled\":" + (enabled ? "true" : "false") + sentryExtra + "}}");
        File.SetLastWriteTimeUtc(_config, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++_stamp));
    }

    public async Task InitializeAsync()
    {
        _cert = Lan.Certificate(_root);
        for (var attempt = 0; ; attempt++)
        {
            (_local, _usbPort, _wifi) = (UsbLink.FreeLoopbackPort(), UsbLink.FreeLoopbackPort(), UsbLink.FreeLoopbackPort());
            if (_local == _usbPort || _local == _wifi || _usbPort == _wifi) continue;
            try { _app = await StartAsync(); break; }
            catch (IOException) when (attempt < 5) { }
        }
        var thumbprint = _cert.Thumbprint;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && cert.GetCertHashString() == thumbprint },
        }) { Timeout = TimeSpan.FromSeconds(20) };
    }

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, _local);
            k.Listen(IPAddress.Loopback, _usbPort, l => l.UseHttps(_cert!));
            k.Listen(IPAddress.Loopback, _wifi, l => l.UseHttps(_cert!));
        });
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
        _sentry = new SentryService(_store, _push, NullLogger.Instance, Path.Combine(_root, "sentry"), null, null);
        builder.Services.AddSingleton(_store);
        builder.Services.AddSingleton(_sentry);
        var app = builder.Build();
        var usb = new UsbLink(_usbPort, "pin");
        usb.SetKey("serial1", UsbKey);
        _auth = LocalAuth.Load(_root, _local);
        var gate = new RequestGate(_local, [$"http://127.0.0.1:{_local}", $"http://localhost:{_local}"], usb, _wifi, _store,
            _ => false, NullLogger.Instance, _auth) { Phones = _phones };
        app.UseRouting();
        app.Use(gate.InvokeAsync);
        app.MapSentry(gate);
        await app.StartAsync();
        return app;
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null) { await _app.StopAsync(); await _app.DisposeAsync(); }
        _cert?.Dispose();
        _push.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    // who is asking: this computer, a phone over USB or Wi-Fi (with its own key, the old shared key or the webhook key)
    public enum As { Nobody, Local, LocalWebhookKey, LocalWebhookQuery, Usb, UsbNoDevice, UsbWrongKey, Wifi, WifiShared, WifiWebhook, WifiNoKey }

    private async Task<HttpResponseMessage> Send(As who, HttpMethod method, string path, HttpContent? content = null, string? device = null)
    {
        var (port, https) = who switch
        {
            As.Nobody or As.Local or As.LocalWebhookKey or As.LocalWebhookQuery => (_local, false),
            As.Usb or As.UsbNoDevice or As.UsbWrongKey => (_usbPort, true),
            _ => (_wifi, true),
        };
        if (who == As.LocalWebhookQuery) path += (path.Contains('?') ? "&" : "?") + "token=" + WebhookKey;
        var m = new HttpRequestMessage(method, $"{(https ? "https" : "http")}://127.0.0.1:{port}{path}") { Content = content };
        string? bearer = who switch
        {
            As.LocalWebhookKey or As.WifiWebhook => WebhookKey,
            As.Usb or As.UsbNoDevice => UsbKey,
            As.UsbWrongKey => "not-the-usb-key-0123456789abcdef01234567",
            As.Wifi => _phoneKey,
            As.WifiShared => SharedKey,
            _ => null,
        };
        if (bearer is not null) m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (who == As.Local) m.Headers.Add(LocalAuth.Header, LocalKey);
        // the id a phone sends; over Wi-Fi the gate replaces it with the one its key was paired with
        var sent = device ?? (who is As.Usb or As.UsbWrongKey ? UsbPhone : who is As.Wifi or As.WifiShared ? OtherPhone : null);
        if (sent is not null && who != As.UsbNoDevice) m.Headers.Add("X-PhoneBox-Device", sent);
        m.Headers.Add("X-PhoneBox-Model", "TestPhone");
        return await _http!.SendAsync(m);
    }

    private static StringContent EventBody(string json) => new(json, Encoding.UTF8, "application/json");

    private static ByteArrayContent JpegBody(byte[] bytes, string type = "image/jpeg")
    {
        var c = new ByteArrayContent(bytes);
        c.Headers.ContentType = new MediaTypeHeaderValue(type);
        return c;
    }

    // ---------------------------------------------------------------- who may read

    [Theory]
    [InlineData(As.Local, HttpStatusCode.OK)]
    [InlineData(As.Usb, HttpStatusCode.OK)]
    [InlineData(As.Wifi, HttpStatusCode.OK)]
    [InlineData(As.Nobody, HttpStatusCode.Unauthorized)]
    [InlineData(As.LocalWebhookKey, HttpStatusCode.Unauthorized)]
    [InlineData(As.LocalWebhookQuery, HttpStatusCode.Unauthorized)]
    [InlineData(As.WifiWebhook, HttpStatusCode.Forbidden)]
    [InlineData(As.WifiNoKey, HttpStatusCode.Forbidden)]
    [InlineData(As.UsbWrongKey, HttpStatusCode.Unauthorized)]
    [InlineData(As.WifiShared, HttpStatusCode.Forbidden)] // the old shared key proves no device
    public async Task TheReadApiIsForThisComputerAndThePhones(As who, HttpStatusCode expected)
    {
        foreach (var path in new[] { "/api/sentry/status", "/api/sentry/events?limit=5" })
        {
            using var res = await Send(who, HttpMethod.Get, path);
            Assert.Equal(expected, res.StatusCode);
        }
    }

    [Theory]
    [InlineData(As.Nobody)]
    [InlineData(As.LocalWebhookKey)]
    [InlineData(As.LocalWebhookQuery)]
    [InlineData(As.WifiWebhook)]
    [InlineData(As.WifiShared)]
    public async Task TheWebhookKeyAndStrangersCommandNothing(As who)
    {
        _sentry!.State(UsbPhone, null);
        foreach (var path in new[] { "/api/sentry/arm", "/api/sentry/disarm", "/api/sentry/snapshot", "/api/sentry/forget?device=" + UsbPhone })
        {
            using var res = await Send(who, HttpMethod.Post, path);
            Assert.True(res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"{who} {path}: {res.StatusCode}");
        }
        Assert.False(_sentry.State(UsbPhone, null).Armed);
        Assert.Null(_sentry.State(UsbPhone, null).SnapshotRequest);
        Assert.Single(_sentry.Status());
    }

    [Fact]
    public async Task PhotosAreNeverServedWithoutAKey()
    {
        Assert.Equal(SentryResult.Ok, _sentry!.StoreSnapshot(UsbPhone, null, "motion", null, SentryServiceTests.Jpeg));
        foreach (var who in new[] { As.Nobody, As.LocalWebhookKey, As.WifiNoKey, As.WifiWebhook, As.WifiShared })
            foreach (var path in new[] { "/api/sentry/snapshot/latest", "/api/sentry/snapshot/0?device=" + UsbPhone })
            {
                using var res = await Send(who, HttpMethod.Get, path);
                Assert.NotEqual(HttpStatusCode.OK, res.StatusCode);
                Assert.NotEqual("image/jpeg", res.Content.Headers.ContentType?.MediaType);
            }
        // a cookie a browser holds for the panel's pictures opens nothing here either (no image cookie path)
        Assert.DoesNotContain(LocalAuth.ImagePaths, p => p.StartsWith("/api/sentry", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(As.Local)]
    [InlineData(As.Usb)]
    [InlineData(As.Wifi)]
    public async Task ThePhotosAreServedAsJpegs(As who)
    {
        _sentry!.StoreSnapshot(UsbPhone, null, "motion", null, SentryServiceTests.Jpeg);
        using var res = await Send(who, HttpMethod.Get, "/api/sentry/snapshot/latest?device=" + UsbPhone);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("image/jpeg", res.Content.Headers.ContentType?.MediaType);
        Assert.Equal(SentryServiceTests.Jpeg, await res.Content.ReadAsByteArrayAsync());
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("motion", res.Headers.GetValues("X-Sentry-Reason").Single());
        Assert.Contains("no-store", res.Headers.CacheControl!.ToString());
        using var none = await Send(who, HttpMethod.Get, "/api/sentry/snapshot/1?device=" + UsbPhone);
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        using var bad = await Send(who, HttpMethod.Get, "/api/sentry/snapshot/latest?device=../x");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    // ---------------------------------------------------------------- the phone's own endpoints

    [Fact]
    public async Task TheStateIsForThePhonesOnly()
    {
        using (var local = await Send(As.Local, HttpMethod.Get, "/api/sentry/state")) Assert.Equal(HttpStatusCode.Forbidden, local.StatusCode);
        using var res = await Send(As.Usb, HttpMethod.Get, "/api/sentry/state");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.True(json.GetProperty("enabled").GetBoolean());
        Assert.False(json.GetProperty("armed").GetBoolean());
        Assert.Equal(50, json.GetProperty("sensitivity").GetInt32());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("snapshotRequest").ValueKind);
        using var noId = await Send(As.UsbNoDevice, HttpMethod.Get, "/api/sentry/state");
        Assert.Equal(HttpStatusCode.BadRequest, noId.StatusCode);
    }

    [Fact]
    public async Task AWifiPhoneIsTheDeviceItsKeyWasPairedWith()
    {
        // it names another phone in the header and in the body: both are ignored
        using var res = await Send(As.Wifi, HttpMethod.Post, "/api/sentry/event",
            EventBody("{\"type\":\"armed\",\"at\":1700000000000,\"device\":\"" + OtherPhone + "\"}"), device: OtherPhone);
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        Assert.True(_sentry!.State(WifiPhone, null).Armed);
        Assert.DoesNotContain(_sentry.Status(), s => JsonSerializer.SerializeToElement(s).GetProperty("device").GetString() == OtherPhone);
    }

    [Fact]
    public async Task APhoneCommandsOnlyItself()
    {
        _sentry!.State(OtherPhone, null);
        using (var other = await Send(As.Wifi, HttpMethod.Post, "/api/sentry/arm?device=" + OtherPhone))
            Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        using (var usbOther = await Send(As.Usb, HttpMethod.Post, "/api/sentry/snapshot?device=" + OtherPhone))
            Assert.Equal(HttpStatusCode.Forbidden, usbOther.StatusCode);
        Assert.False(_sentry.State(OtherPhone, null).Armed);
        Assert.Null(_sentry.State(OtherPhone, null).SnapshotRequest);

        var seq = _push.Seq;
        using (var own = await Send(As.Wifi, HttpMethod.Post, "/api/sentry/arm"))
        {
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            Assert.Equal(WifiPhone, JsonDocument.Parse(await own.Content.ReadAsStringAsync()).RootElement.GetProperty("devices")[0].GetString());
        }
        using (var named = await Send(As.Wifi, HttpMethod.Post, "/api/sentry/snapshot?device=" + WifiPhone)) Assert.Equal(HttpStatusCode.OK, named.StatusCode);
        Assert.True(_sentry.State(WifiPhone, null).Armed);
        Assert.NotNull(_sentry.State(WifiPhone, null).SnapshotRequest);
        Assert.False(_sentry.State(OtherPhone, null).Armed); // "all phones" is this computer's only
        var e = _push.Since(seq).First(x => x.Kind == "sentry").Data!.Value;
        Assert.Equal(WifiPhone, e.GetProperty("device").GetString());
        Assert.True(e.GetProperty("armed").GetBoolean());
    }

    [Fact]
    public async Task ThisComputerCommandsEveryPhoneOrOne()
    {
        _sentry!.State(UsbPhone, null);
        _sentry.State(OtherPhone, null);
        using (var all = await Send(As.Local, HttpMethod.Post, "/api/sentry/arm")) Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.True(_sentry.State(UsbPhone, null).Armed);
        Assert.True(_sentry.State(OtherPhone, null).Armed);
        using (var one = await Send(As.Local, HttpMethod.Post, "/api/sentry/disarm?device=" + OtherPhone)) Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.False(_sentry.State(OtherPhone, null).Armed);
        using (var shot = await Send(As.Local, HttpMethod.Post, "/api/sentry/snapshot?device=" + UsbPhone)) Assert.Equal(HttpStatusCode.OK, shot.StatusCode);
        Assert.NotNull(_sentry.State(UsbPhone, null).SnapshotRequest);
        using (var bad = await Send(As.Local, HttpMethod.Post, "/api/sentry/arm?device=a/b")) Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        // a photo comes from a phone, not from this computer
        using (var upload = await Send(As.Local, HttpMethod.Post, "/api/sentry/snapshot?reason=motion", JpegBody(SentryServiceTests.Jpeg)))
            Assert.Equal(HttpStatusCode.Forbidden, upload.StatusCode);
        // forget is this computer's alone (not even on the phones' allow-list)
        using (var phoneForget = await Send(As.Wifi, HttpMethod.Post, "/api/sentry/forget?device=" + WifiPhone)) Assert.Equal(HttpStatusCode.Forbidden, phoneForget.StatusCode);
        using (var usbForget = await Send(As.Usb, HttpMethod.Post, "/api/sentry/forget?device=" + UsbPhone)) Assert.Equal(HttpStatusCode.Forbidden, usbForget.StatusCode);
        using (var forget = await Send(As.Local, HttpMethod.Post, "/api/sentry/forget?device=" + OtherPhone)) Assert.Equal(HttpStatusCode.OK, forget.StatusCode);
        Assert.Single(_sentry.Status());
        WriteConfig(enabled: false);
        using var off = await Send(As.Local, HttpMethod.Post, "/api/sentry/arm");
        Assert.Equal(HttpStatusCode.Forbidden, off.StatusCode);
    }

    [Fact]
    public async Task EventsAreCheckedAndBounded()
    {
        async Task<HttpStatusCode> Post(string json)
        {
            using var res = await Send(As.Usb, HttpMethod.Post, "/api/sentry/event", EventBody(json));
            return res.StatusCode;
        }
        Assert.Equal(HttpStatusCode.NoContent, await Post("{\"type\":\"error\",\"at\":1700000000000,\"detail\":\"no camera\"}"));
        Assert.Equal(HttpStatusCode.NoContent, await Post("{\"type\":\"battery\",\"at\":1700000000000,\"value\":55}"));
        Assert.Equal(HttpStatusCode.BadRequest, await Post("{\"type\":\"boom\",\"at\":1}"));
        Assert.Equal(HttpStatusCode.BadRequest, await Post("{\"type\":\"error\"}"));
        Assert.Equal(HttpStatusCode.BadRequest, await Post("{\"type\":\"error\",\"at\":\"soon\"}"));
        Assert.Equal(HttpStatusCode.BadRequest, await Post("{\"type\":\"error\",\"at\":1,\"value\":\"x\"}"));
        Assert.Equal(HttpStatusCode.BadRequest, await Post("{\"type\":\"error\",\"at\":1,\"detail\":5}"));
        Assert.Equal(HttpStatusCode.BadRequest, await Post("{\"type\":\"error\",\"at\":1,\"detail\":\"\\ud800\"}"));
        Assert.Equal(HttpStatusCode.BadRequest, await Post("[1,2]"));
        Assert.Equal(HttpStatusCode.BadRequest, await Post("not json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Post("{\"type\":\"error\",\"at\":1,\"detail\":\"" + new string('x', SentryService.MaxEventBytes) + "\"}"));
        // without a stated length too
        var chunked = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("{\"detail\":\"" + new string('y', 10_000) + "\"}")));
        chunked.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using (var m = await SendChunked(As.Usb, "/api/sentry/event", chunked)) Assert.Equal(HttpStatusCode.RequestEntityTooLarge, m.StatusCode);
        Assert.Equal("no camera", Assert.Single(_sentry!.Events(UsbPhone, 10)).Detail);

        // this computer does not post a phone's events
        using (var local = await Send(As.Local, HttpMethod.Post, "/api/sentry/event", EventBody("{\"type\":\"error\",\"at\":1}")))
            Assert.Equal(HttpStatusCode.Forbidden, local.StatusCode);
        WriteConfig(enabled: false);
        Assert.Equal(HttpStatusCode.Forbidden, await Post("{\"type\":\"error\",\"at\":1}"));
    }

    private async Task<HttpResponseMessage> SendChunked(As who, string path, HttpContent content)
    {
        var m = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{(who == As.Usb ? _usbPort : _wifi)}{path}") { Content = content };
        m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", who == As.Usb ? UsbKey : _phoneKey);
        m.Headers.Add("X-PhoneBox-Device", UsbPhone);
        m.Headers.TransferEncodingChunked = true;
        return await _http!.SendAsync(m);
    }

    [Fact]
    public async Task UploadsAreBoundedAndMustBeJpegs()
    {
        async Task<HttpStatusCode> Upload(HttpContent body, string query = "?reason=motion")
        {
            using var res = await Send(As.Wifi, HttpMethod.Post, "/api/sentry/snapshot" + query, body);
            return res.StatusCode;
        }
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Upload(JpegBody(SentryServiceTests.Jpeg, "image/png")));
        Assert.Equal(HttpStatusCode.BadRequest, await Upload(JpegBody(Encoding.ASCII.GetBytes("<html>hello</html>"))));
        Assert.Equal(HttpStatusCode.BadRequest, await Upload(JpegBody(SentryServiceTests.Jpeg), "?reason=../../etc"));
        Assert.Equal(HttpStatusCode.BadRequest, await Upload(JpegBody(SentryServiceTests.Jpeg), "")); // image/jpeg without a reason
        var big = new byte[SentryService.MaxSnapshotBytes + 1];
        SentryServiceTests.Jpeg.CopyTo(big, 0);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Upload(JpegBody(big)));
        var chunked = new StreamContent(new MemoryStream(big));
        chunked.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        using (var m = await SendChunked(As.Wifi, "/api/sentry/snapshot?reason=motion", chunked)) Assert.Equal(HttpStatusCode.RequestEntityTooLarge, m.StatusCode);
        Assert.DoesNotContain(_sentry!.Status(), s => JsonSerializer.SerializeToElement(s).GetProperty("snapshotCount").GetInt32() > 0);

        // a request id answers the photo request
        using (var ask = await Send(As.Local, HttpMethod.Post, "/api/sentry/snapshot?device=" + WifiPhone)) Assert.Equal(HttpStatusCode.OK, ask.StatusCode);
        var id = _sentry.State(WifiPhone, null).SnapshotRequest;
        Assert.Equal(HttpStatusCode.NoContent, await Upload(JpegBody(SentryServiceTests.Jpeg), "?reason=request&id=" + id));
        Assert.Null(_sentry.State(WifiPhone, null).SnapshotRequest);
        Assert.Equal(SentryServiceTests.Jpeg, _sentry.Snapshot(WifiPhone, 0)!.Jpeg);
        // over USB too, stored under the id the USB app sent
        using (var usb = await Send(As.Usb, HttpMethod.Post, "/api/sentry/snapshot?reason=tamper", JpegBody(SentryServiceTests.Jpeg)))
            Assert.Equal(HttpStatusCode.NoContent, usb.StatusCode);
        Assert.Equal("tamper", _sentry.Snapshot(UsbPhone, 0)!.Reason);
        // a photo taken on the phone itself comes as a request without an id; an id that is no token counts as none
        Assert.Equal(HttpStatusCode.NoContent, await Upload(JpegBody(SentryServiceTests.Jpeg), "?reason=request&id="));
        Assert.Equal(HttpStatusCode.NoContent, await Upload(JpegBody(SentryServiceTests.Jpeg), "?reason=request&id=" + Uri.EscapeDataString("<x y>")));
        Assert.Equal("request", _sentry.Snapshot(WifiPhone, 0)!.Reason);
    }

    [Fact]
    public async Task TheStateRefusesOnlyRealAuthorisationFailures()
    {
        // the phone stops its camera on 403 or 404 from the state, so being off, or full, is an answer, not a refusal
        WriteConfig(enabled: false);
        using (var off = await Send(As.Wifi, HttpMethod.Get, "/api/sentry/state"))
        {
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
            Assert.False(JsonDocument.Parse(await off.Content.ReadAsStringAsync()).RootElement.GetProperty("enabled").GetBoolean());
        }
        WriteConfig(enabled: true, ",\"camera\":\"back\"");
        for (var i = 0; i < SentryService.MaxDevices; i++) _sentry!.State("filler" + i, null);
        using (var full = await Send(As.Wifi, HttpMethod.Get, "/api/sentry/state"))
        {
            Assert.Equal(HttpStatusCode.OK, full.StatusCode);
            var json = JsonDocument.Parse(await full.Content.ReadAsStringAsync()).RootElement;
            Assert.False(json.GetProperty("armed").GetBoolean());
            Assert.Equal("back", json.GetProperty("camera").GetString());
        }
        using var shared = await Send(As.WifiShared, HttpMethod.Get, "/api/sentry/state");
        Assert.Equal(HttpStatusCode.Forbidden, shared.StatusCode);
        Assert.Contains("own", await shared.Content.ReadAsStringAsync());
    }
}
