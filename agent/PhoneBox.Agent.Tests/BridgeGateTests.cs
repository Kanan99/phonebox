using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The bridge endpoints behind the agent's real request gate, on real sockets: a local HTTP port, a USB tunnel port and a
/// Wi-Fi port, both TLS, the way Program.cs sets them up. The ports are free loopback ports picked for the test, never the
/// agent's own; the pasteboard is a fake, so no test touches a clipboard.
/// </summary>
public sealed class BridgeGateTests : IAsyncLifetime
{
    private const string UsbKey = "usb-key-0123456789abcdef0123456789abcdef";
    private const string WifiKey = "wifi-key-0123456789abcdef0123456789abcdef";
    private const string WebhookKey = "hook-key-0123456789abcdef0123456789abcdef";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pb-bridge-gate-" + Guid.NewGuid());
    private readonly string _config;
    private readonly ConfigStore _store;
    private readonly FakePasteboard _pb = new();
    private readonly BridgeStream _stream = new();
    private int _stamp;
    private WebApplication? _app;
    private X509Certificate2? _cert;
    private HttpClient? _http;
    private UsbLink? _usb;
    private LocalAuth? _auth;
    private DateTimeOffset _now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private int _local, _usbPort, _wifi;
    private string LocalKey => LocalAuth.ReadKey(_auth!.KeyFile)!;

    public BridgeGateTests()
    {
        Directory.CreateDirectory(_root);
        _config = Path.Combine(_root, "config.json");
        _store = new ConfigStore(_config);
        WriteConfig(wifiOn: true, wifiKey: WifiKey, clipboard: true);
        _phones = new PhoneKeys(_root);
        _phones.SettingsSaved(_store.Get().Lan); // as Program.cs does at start
    }

    private readonly PhoneKeys _phones;

    private void WriteConfig(bool wifiOn, string wifiKey, bool clipboard, bool acceptSharedKey = true)
    {
        static string Bool(bool b) => b ? "true" : "false";
        File.WriteAllText(_config, "{\"lan\":{\"enabled\":" + Bool(wifiOn) + ",\"token\":\"" + wifiKey + "\",\"webhookToken\":\"" + WebhookKey
            + "\",\"acceptSharedKey\":" + Bool(acceptSharedKey) + "},\"bridge\":{\"clipboard\":" + Bool(clipboard) + "}"
            // keys MQTT fills: a subscription's and a toggle action's state key (MQTT itself off: they stay MQTT's)
            + ",\"mqtt\":{\"subscriptions\":[{\"topic\":\"home/temp\",\"key\":\"sensor-temp\"}],\"actions\":[{\"id\":\"lock\","
            + "\"kind\":\"toggle\",\"topic\":\"home/lock/set\",\"payload\":\"ON\",\"payloadOff\":\"OFF\",\"stateKey\":\"lock-state\"}]}}");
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
            catch (IOException) when (attempt < 5) { /* another process took a port between picking and binding it */ }
        }
        var thumbprint = _cert.Thumbprint;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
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
            k.Listen(IPAddress.Loopback, _wifi, l => l.UseHttps(_cert!)); // the agent's is on every address; loopback is enough here
        });
        builder.Services.AddSingleton(_store);
        builder.Services.AddSingleton(_stream);
        builder.Services.AddSingleton(_ => new ClipboardBridge(_pb, _store, _stream, NullLogger<ClipboardBridge>.Instance));
        var app = builder.Build();
        _usb = new UsbLink(_usbPort, "pin");
        _usb.SetKey("serial1", UsbKey);
        _auth = LocalAuth.Load(_root, _local, () => _now);
        var gate = new RequestGate(_local, [$"http://127.0.0.1:{_local}", $"http://localhost:{_local}"], _usb, _wifi, _store,
            ctx => ctx.Request.Path == "/api/controls/spotify/callback" && ctx.Request.Query["state"] == "pending", NullLogger.Instance, _auth)
            { Phones = _phones };
        // as Program.cs does: the panel's /agent/api/… is /api/… on the local port, before routing and the gate
        app.Use((ctx, next) =>
        {
            if (ctx.Connection.LocalPort == _local && ctx.Request.Path.StartsWithSegments("/agent/api", out var rest)) ctx.Request.Path = "/api" + rest;
            return next(ctx);
        });
        app.UseWebSockets();
        app.UseRouting();
        app.Use(gate.InvokeAsync);
        BridgeApi.Map(app, gate);
        // an endpoint the gate alone must keep from the local port, whatever the bridge endpoints check themselves
        app.MapGet("/api/bridge/probe", () => Results.Ok());
        // stand-ins for the local port's own endpoints: only the gate decides who reaches them
        app.MapGet("/api/settings", () => Results.Text("secrets"));
        app.MapGet("/", () => Results.Text("settings page"));
        app.MapGet("/panel/{*file}", (string? file) => Results.Text("panel " + file));
        app.MapGet("/favicon.ico", () => Results.Text("icon"));
        app.MapGet("/api/controls/spotify/callback", () => Results.Text("spotify"));
        app.MapGet("/api/info", (HttpContext ctx) => Results.Text(LocalAuth.IsGuest(ctx) ? "guest" : "full"));
        // the webhook API as Program.cs maps it
        app.MapMethods("/api/push/{key}", ["POST", "PUT"], (string key) => Results.Text("pushed " + key));
        app.MapGet("/api/push", () => Results.Text("every pushed value"));
        app.MapGet("/api/push/{key}", (string key) => Results.Text("value of " + key));
        app.MapDelete("/api/push/{key}", (string key) => Results.Text("deleted " + key));
        app.MapDelete("/api/push", () => Results.Text("deleted all"));
        app.MapPost("/api/notify", () => Results.Text("notified"));
        app.MapPost("/api/goto/{page}", (string page) => Results.Text("went to " + page));
        app.MapPost("/api/refresh", () => Results.Text("refreshed"));
        // a pairing claim with a wrong code, as the real endpoint answers it
        app.MapPost("/api/pair/claim", () => Results.StatusCode(StatusCodes.Status403Forbidden));
        app.MapMethods("/api/wallpaper", ["GET", "POST"], () => Results.Text("picture"));
        app.MapGet("/api/wallpaper/x", () => Results.Text("other"));
        app.MapGet("/api/wallpaperx", () => Results.Text("other"));
        app.MapGet("/api/apps/icon", () => Results.Text("icon"));
        app.MapGet("/api/apps/open", () => Results.Text("opened"));
        app.MapGet("/api/apps", () => Results.Text("apps"));
        // stand-ins for the live stream and the trackpad's WebSocket: long-lived, until the session ends
        app.MapGet("/api/test-stream", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                await ctx.Response.WriteAsync("data: x\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                await Task.Delay(100, ctx.RequestAborted);
            }
        });
        // the same, on paths the Wi-Fi port serves (the live stream's and the trackpad's namespaces), and an endpoint that
        // says which device the request is for
        app.MapGet("/api/stream/test", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                await ctx.Response.WriteAsync("data: x\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                await Task.Delay(100, ctx.RequestAborted);
            }
        });
        app.MapGet("/api/state/device", (HttpContext ctx) => Results.Text(ctx.Request.Headers["X-PhoneBox-Device"].ToString()));
        app.MapPost("/api/pair/upgrade", (HttpContext ctx) => Program.UpgradePairing(ctx, _phones, NullLogger.Instance));
        app.Map("/api/trackpad/test", TestSocket);
        app.Map("/api/test-socket", TestSocket);
        static async Task TestSocket(HttpContext ctx)
        {
            if (!ctx.WebSockets.IsWebSocketRequest) return;
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            using var signedOut = LocalAuth.CloseOnSessionEnd(ctx, ws, stop);
            try { while ((await ws.ReceiveAsync(new byte[16], stop.Token)).MessageType != System.Net.WebSockets.WebSocketMessageType.Close) { } }
            catch (Exception ex) when (ex is OperationCanceledException or System.Net.WebSockets.WebSocketException) { }
        }
        await app.StartAsync();
        return app;
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null) { await _app.StopAsync(); await _app.DisposeAsync(); }
        _cert?.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Url(string via, string path) => via switch
    {
        "local" => $"http://127.0.0.1:{_local}{path}",
        "usb" => $"https://127.0.0.1:{_usbPort}{path}",
        _ => $"https://127.0.0.1:{_wifi}{path}",
    };

    private static HttpRequestMessage Message(HttpMethod method, string url, string? key, string? text = null)
    {
        var m = new HttpRequestMessage(method, url);
        if (key is not null) m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (text is not null) m.Content = new StringContent("{\"text\":\"" + text + "\"}", Encoding.UTF8, "application/json");
        return m;
    }

    private async Task<HttpStatusCode> Post(string via, string? key, string text = "hello")
    {
        using var res = await _http!.SendAsync(Message(HttpMethod.Post, Url(via, "/api/bridge/clipboard"), key, text));
        return res.StatusCode;
    }

    private async Task<HttpResponseMessage> OpenStream(string via, string? key, string path = "/api/bridge/stream") =>
        await _http!.SendAsync(Message(HttpMethod.Get, Url(via, path), key), HttpCompletionOption.ResponseHeadersRead);

    // ---- the local port ----

    [Theory]
    [InlineData("/api/bridge/clipboard")]
    [InlineData("/api/bridge/stream")]
    [InlineData("/api/bridge/stream/")]
    [InlineData("/API/BRIDGE/STREAM")]
    [InlineData("/api/bridge/probe")]
    public async Task TheLocalPortRefusesTheBridgeEvenWithAPhonesKey(string path)
    {
        foreach (var key in new[] { null, UsbKey, WifiKey })
        {
            // the local key does not open it either
            using var getMessage = Message(HttpMethod.Get, Url("local", path), key);
            getMessage.Headers.Add(LocalAuth.Header, LocalKey);
            using var get = await _http!.SendAsync(getMessage);
            Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
            using var postMessage = Message(HttpMethod.Post, Url("local", path), key, "from a local process");
            postMessage.Headers.Add(LocalAuth.Header, LocalKey);
            using var post = await _http.SendAsync(postMessage);
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        }
        Assert.Equal(0, _pb.Writes);
    }

    [Fact]
    public async Task ALocalProcessHearsNothingCopiedOnTheMac()
    {
        using var message = Message(HttpMethod.Get, Url("local", "/api/bridge/stream"), null);
        message.Headers.Add(LocalAuth.Header, LocalKey);
        using var res = await _http!.SendAsync(message, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.NotEqual("text/event-stream", res.Content.Headers.ContentType?.MediaType);
    }

    // ---- the local key ----

    private async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Local(HttpMethod method, string path,
        Action<HttpRequestMessage>? with = null, HttpContent? content = null)
    {
        using var m = new HttpRequestMessage(method, Url("local", path)) { Content = content };
        with?.Invoke(m);
        var res = await _http!.SendAsync(m);
        return (res.StatusCode, await res.Content.ReadAsStringAsync(), res);
    }

    private static Action<HttpRequestMessage> WithHeader(string name, string value) => m => m.Headers.TryAddWithoutValidation(name, value);

    // a client that keeps no cookies and follows no redirects, so each test sees exactly what the agent answered
    private string? CookieFrom(HttpResponseMessage res) =>
        res.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.FirstOrDefault(c => c.StartsWith(_auth!.ImageCookieName + "=", StringComparison.Ordinal)) : null;

    private static StringContent KeyBody(string key) => new("{\"key\":\"" + key + "\"}", Encoding.UTF8, "application/json");

    // signs in with the key as the settings page does: the session token comes in the answer's body
    private async Task<(string Session, string ImageCookie)> SignIn()
    {
        var (status, body, res) = await Local(HttpMethod.Post, LocalAuth.LoginPath, content: KeyBody(LocalKey));
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        return (doc.RootElement.GetProperty("session").GetString()!, CookieFrom(res)!.Split(';')[0]);
    }

    private static Action<HttpRequestMessage> WithSession(string token) => WithHeader(LocalAuth.SessionHeader, token);

    [Fact]
    public async Task WithoutTheLocalKeyTheSettingsAreRefused()
    {
        var (status, body, res) = await Local(HttpMethod.Get, "/api/settings");
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal("local-key", doc.RootElement.GetProperty("error").GetString());
        // the path is not secret, and the settings page shows it so the key can be pasted
        Assert.Equal(_auth!.KeyFile, doc.RootElement.GetProperty("keyFile").GetString());
        Assert.DoesNotContain(LocalKey, body);
        res.Dispose();
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData("")]
    [InlineData(UsbKey)]
    [InlineData(WebhookKey)]
    public async Task AWrongLocalKeyIsRefused(string key)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings", WithHeader(LocalAuth.Header, key))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings", WithSession(key))).Status);
        // a phone's key or the webhook key is not the local key
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings", WithHeader("Authorization", "Bearer " + key))).Status);
    }

    [Fact]
    public async Task TheLocalKeyOpensTheSettings()
    {
        var (status, body, _) = await Local(HttpMethod.Get, "/api/settings", WithHeader(LocalAuth.Header, LocalKey));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("secrets", body);
    }

    [Fact]
    public async Task TheSessionTokenOpensTheSettingsButNoCookieDoes()
    {
        var (session, image) = await SignIn();
        Assert.DoesNotContain(LocalKey, session);
        var (status, body, _) = await Local(HttpMethod.Get, "/api/settings", WithSession(session));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("secrets", body);
        // a cookie goes to every port on 127.0.0.1, so no cookie opens the API: not the token as a cookie, not the image one
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings", WithHeader("Cookie", $"pb_local_{_local}={session}"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings", WithHeader("Cookie", image))).Status);
        // nor the token in the query, except on a WebSocket (the trackpad), which cannot send a header
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings?s=" + session)).Status);
    }

    [Fact]
    public async Task TheImageCookieOpensOnlyThePicturesAndOnlyForGet()
    {
        var (session, image) = await SignIn();
        var cookie = CookieFrom((await Local(HttpMethod.Post, LocalAuth.LoginPath, content: KeyBody(LocalKey))).Response)!;
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(session, cookie);
        var withImage = WithHeader("Cookie", image);
        foreach (var path in new[] { "/api/wallpaper?v=3", "/agent/api/wallpaper", "/api/apps/icon?id=x", "/API/WALLPAPER" })
            Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Get, path, withImage)).Status);
        foreach (var path in new[] { "/api/wallpaper/x", "/api/wallpaperx", "/api/apps/open", "/api/settings", "/agent/api/settings", "/api/apps" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, path, withImage)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, "/api/wallpaper", withImage)).Status);
        // a page that lost it asks again with its session; the same one comes back
        var (status, _, res) = await Local(HttpMethod.Post, LocalAuth.ImageCookiePath, WithSession(session));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(image, CookieFrom(res)!.Split(';')[0]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, LocalAuth.ImageCookiePath)).Status);
        // it ends with the sessions
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Post, LocalAuth.LogoutAllPath, WithSession(session))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/wallpaper", withImage)).Status);
    }

    [Theory]
    [InlineData("/", "settings page")]
    [InlineData("/panel/x", "panel x")]
    [InlineData("/favicon.ico", "icon")]
    [InlineData("/api/controls/spotify/callback?state=pending", "spotify")]
    [InlineData("/api/info", "guest")]
    public async Task WhatHoldsNoSecretIsOpenWithoutTheKey(string path, string expected)
    {
        var (status, body, _) = await Local(HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(expected, body);
    }

    [Fact]
    public async Task TheSpotifyReturnIsOpenOnlyWhileASignInWaits()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/controls/spotify/callback?state=other")).Status);
    }

    [Fact]
    public async Task InfoWithTheKeyIsTheFullAnswer()
    {
        Assert.Equal("full", (await Local(HttpMethod.Get, "/api/info", WithHeader(LocalAuth.Header, LocalKey))).Body);
    }

    [Fact]
    public async Task TheWebhookKeyOpensOnlyTheWebhooksOnTheLocalPort()
    {
        var bearer = await Local(HttpMethod.Post, "/api/push/temp", WithHeader("Authorization", "Bearer " + WebhookKey), new StringContent("21"));
        Assert.Equal(HttpStatusCode.OK, bearer.Status);
        Assert.Equal("pushed temp", bearer.Body);
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Post, "/api/push/temp?token=" + WebhookKey, content: new StringContent("21"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, "/api/push/temp", content: new StringContent("21"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, "/api/push/temp?token=wrong", content: new StringContent("21"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Post, "/api/push/temp", WithHeader(LocalAuth.Header, LocalKey), new StringContent("21"))).Status);
        // not the rest of the API
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings", WithHeader("Authorization", "Bearer " + WebhookKey))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings?token=" + WebhookKey)).Status);
    }

    // ---- the webhook key only sends (S3) ----

    private async Task<(HttpStatusCode Status, string Body)> Wifi(HttpMethod method, string path, string? key, string? body = "21")
    {
        using var m = Message(method, Url("wifi", path), key);
        if (body is not null && method != HttpMethod.Get && method != HttpMethod.Delete) m.Content = new StringContent(body);
        using var res = await _http!.SendAsync(m);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private static readonly string[] WebhookSends = ["POST /api/push/temp", "PUT /api/push/temp", "POST /api/push/temp/", "POST /api/notify",
        "POST /api/goto/music", "POST /api/goto/next", "POST /api/refresh"];

    // reading or removing pushed values (MQTT readings among them), and anything that is not a send
    private static readonly string[] NotWebhookSends = ["GET /api/push", "GET /api/push/temp", "GET /api/push/sensor-temp", "DELETE /api/push/temp",
        "DELETE /api/push", "GET /api/notify", "GET /api/refresh", "POST /api/push", "POST /api/push/a/b", "PUT /api/notify"];

    private static (HttpMethod Method, string Path) Split(string request) =>
        (new HttpMethod(request[..request.IndexOf(' ')]), request[(request.IndexOf(' ') + 1)..]);

    [Fact]
    public async Task OnWifiTheWebhookKeySendsButCannotReadOrDelete()
    {
        foreach (var request in WebhookSends)
        {
            var (method, path) = Split(request);
            Assert.True((await Wifi(method, path, WebhookKey)).Status == HttpStatusCode.OK, request + " with the webhook key");
            Assert.True((await Wifi(method, path + "?token=" + WebhookKey, null)).Status == HttpStatusCode.OK, request + " with ?token=");
        }
        foreach (var request in NotWebhookSends)
        {
            var (method, path) = Split(request);
            var sep = path.Contains('?') ? '&' : '?';
            Assert.True((await Wifi(method, path, WebhookKey)).Status == HttpStatusCode.Forbidden, request + " with the webhook key");
            Assert.True((await Wifi(method, path + sep + "token=" + WebhookKey, null)).Status == HttpStatusCode.Forbidden, request + " with ?token=");
        }
    }

    [Fact]
    public async Task OnWifiThePhonesKeyStillReadsAndDeletesPushedValues()
    {
        Assert.Equal((HttpStatusCode.OK, "every pushed value"), await Wifi(HttpMethod.Get, "/api/push", WifiKey));
        Assert.Equal((HttpStatusCode.OK, "value of sensor-temp"), await Wifi(HttpMethod.Get, "/api/push/sensor-temp", WifiKey));
        Assert.Equal((HttpStatusCode.OK, "deleted temp"), await Wifi(HttpMethod.Delete, "/api/push/temp", WifiKey));
        // a key in the URL is never the phone's
        Assert.Equal(HttpStatusCode.Forbidden, (await Wifi(HttpMethod.Get, "/api/push?token=" + WifiKey, null)).Status);
    }

    [Fact]
    public async Task OnTheLocalPortTheWebhookKeySendsButCannotReadOrDelete()
    {
        foreach (var request in WebhookSends)
        {
            var (method, path) = Split(request);
            Assert.True((await Local(method, path, WithHeader("Authorization", "Bearer " + WebhookKey), new StringContent("1"))).Status == HttpStatusCode.OK,
                request + " with the webhook key");
            Assert.True((await Local(method, path + "?token=" + WebhookKey, content: new StringContent("1"))).Status == HttpStatusCode.OK,
                request + " with ?token=");
        }
        foreach (var request in NotWebhookSends)
        {
            var (method, path) = Split(request);
            var refused = await Local(method, path, WithHeader("Authorization", "Bearer " + WebhookKey));
            Assert.True(refused.Status == HttpStatusCode.Unauthorized, request + " with the webhook key");
            Assert.Contains("local-key", refused.Body);
            Assert.True((await Local(method, path + "?token=" + WebhookKey)).Status == HttpStatusCode.Unauthorized, request + " with ?token=");
        }
        // the local key reads and deletes them
        Assert.Equal("every pushed value", (await Local(HttpMethod.Get, "/api/push", WithHeader(LocalAuth.Header, LocalKey))).Body);
        Assert.Equal("deleted temp", (await Local(HttpMethod.Delete, "/api/push/temp", WithHeader(LocalAuth.Header, LocalKey))).Body);
    }

    [Theory]
    [InlineData("wifi", "/api/push/sensor-temp")]   // a subscription's key
    [InlineData("wifi", "/api/push/lock-state")]    // a toggle's state key: a fake "on" would make the next tap send "off"
    [InlineData("wifi", "/api/push/sensor-temp/")]
    [InlineData("local", "/api/push/sensor-temp")]
    [InlineData("local", "/api/push/lock-state")]
    public async Task TheWebhookKeyCannotWriteAKeyMqttFills(string via, string path)
    {
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put })
        {
            HttpStatusCode status;
            string body;
            if (via == "wifi") (status, body) = await Wifi(method, path + "?token=" + WebhookKey, null, "99");
            else (status, body, _) = await Local(method, path, WithHeader("Authorization", "Bearer " + WebhookKey), new StringContent("99"));
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("filled by MQTT", body);
            Assert.DoesNotContain("pushed", body);
        }
        // the phone's key and the local key hold the settings already: they may
        var allowed = via == "wifi"
            ? (await Wifi(HttpMethod.Post, path, WifiKey)).Status
            : (await Local(HttpMethod.Post, path, WithHeader(LocalAuth.Header, LocalKey), new StringContent("1"))).Status;
        Assert.Equal(HttpStatusCode.OK, allowed);
    }

    // ---- pairing claims (S5) ----

    private async Task<HttpStatusCode> Claim(HttpClient http)
    {
        using var m = new HttpRequestMessage(HttpMethod.Post, Url("wifi", "/api/pair/claim"))
        {
            Content = new StringContent("{\"code\":\"wrong\"}", Encoding.UTF8, "application/json"),
        };
        using var res = await http.SendAsync(m);
        return res.StatusCode;
    }

    [Fact]
    public async Task PairingClaimsFromOneAddressAreLimited()
    {
        for (var i = 0; i < PairingClaimLimiter.PerMinute; i++) Assert.Equal(HttpStatusCode.Forbidden, await Claim(_http!));
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.TooManyRequests, await Claim(_http!));
        // the limit is the claim's alone: the phone's key still works from the same address
        Assert.Equal(HttpStatusCode.OK, await Post("wifi", WifiKey, "still paired"));
        // another address is not held up (Linux answers on all of 127.0.0.0/8; elsewhere 127.0.0.2 may not exist)
        if (!OperatingSystem.IsLinux()) return;
        var thumbprint = _cert!.Thumbprint;
        using var other = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && cert.GetCertHashString() == thumbprint },
            ConnectCallback = async (context, ct) =>
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream,System.Net.Sockets.ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                    await socket.ConnectAsync(context.DnsEndPoint, ct);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            },
        }) { Timeout = TimeSpan.FromSeconds(20) };
        Assert.Equal(HttpStatusCode.Forbidden, await Claim(other));
    }

    [Fact]
    public async Task ALoginLinkWorksOnce()
    {
        var link = new Uri(_auth!.LoginUrl());
        var (status, _, res) = await Local(HttpMethod.Get, link.PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, status);
        // the page gets a one-time code in the fragment (the address stays in the history: never the token itself) and
        // trades it for its session token
        var location = res.Headers.Location?.OriginalString;
        Assert.Matches("^/#c=[A-Za-z0-9_-]{43}$", location);
        var code = "{\"code\":\"" + location!["/#c=".Length..] + "\"}";
        var (traded, tradedBody, tradedRes) = await Local(HttpMethod.Post, LocalAuth.LoginPath, content: new StringContent(code));
        Assert.Equal(HttpStatusCode.OK, traded);
        Assert.NotNull(CookieFrom(tradedRes)); // the image cookie
        using (var doc = System.Text.Json.JsonDocument.Parse(tradedBody))
            Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Get, "/api/settings", WithSession(doc.RootElement.GetProperty("session").GetString()!))).Status);
        // the code works once
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, LocalAuth.LoginPath, content: new StringContent(code))).Status);
        // used: the page is shown, without a cookie, and it offers to sign in
        var (again, body, second) = await Local(HttpMethod.Get, link.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, again);
        Assert.Equal("settings page", body);
        Assert.Null(CookieFrom(second));
    }

    [Fact]
    public async Task ALoginLinksCodeIsGoodForThirtySeconds()
    {
        var (_, _, res) = await Local(HttpMethod.Get, new Uri(_auth!.LoginUrl()).PathAndQuery);
        var code = "{\"code\":\"" + res.Headers.Location!.OriginalString["/#c=".Length..] + "\"}";
        _now += LocalAuth.ExchangeLifetime + TimeSpan.FromSeconds(1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, LocalAuth.LoginPath, content: new StringContent(code))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, LocalAuth.LoginPath, content: new StringContent("{\"code\":\"made-up\"}"))).Status);
    }

    [Fact]
    public async Task TheAgentProvesItselfForASessionAndForTheKey()
    {
        var (session, _) = await SignIn();
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(session));
        var hint = Convert.ToHexStringLower(hash)[..8];
        const string nonce = "nonce-0123456789abcdef";
        var (status, body, _) = await Local(HttpMethod.Post, LocalAuth.HelloPath,
            content: new StringContent("{\"nonce\":\"" + nonce + "\",\"hint\":\"" + hint + "\"}"));
        Assert.Equal(HttpStatusCode.OK, status);
        // what the page computes from its token: only the agent that made the session stores the hash it is keyed with
        Assert.Contains(LocalAuth.HelloProof(hash, nonce), body);
        Assert.DoesNotContain(session, body);
        var (keyed, keyedBody, _) = await Local(HttpMethod.Post, LocalAuth.HelloPath, content: new StringContent("{\"nonce\":\"" + nonce + "\",\"key\":true}"));
        Assert.Equal(HttpStatusCode.OK, keyed);
        Assert.Contains(LocalAuth.HelloProof(Encoding.UTF8.GetBytes(LocalKey), nonce), keyedBody);
        // the opener checks the agent the same way before it opens a sign-in link
        Assert.True(LocalAuth.AgentProves(_local, LocalKey));
        Assert.False(LocalAuth.AgentProves(_local, "another-key-0123456789abcdef0123456789abc", TimeSpan.Zero));
        // a session that is gone: the page signs in again
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, LocalAuth.HelloPath,
            content: new StringContent("{\"nonce\":\"" + nonce + "\",\"hint\":\"00000000\"}"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Local(HttpMethod.Post, LocalAuth.HelloPath, content: new StringContent("{\"nonce\":\"short\",\"key\":true}"))).Status);
    }

    [Fact]
    public async Task SigningOutEndsALiveStream()
    {
        var (session, _) = await SignIn();
        using var m = new HttpRequestMessage(HttpMethod.Get, Url("local", "/api/test-stream"));
        m.Headers.Add(LocalAuth.SessionHeader, session);
        using var res = await _http!.SendAsync(m, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        await using var body = await res.Content.ReadAsStreamAsync();
        var buf = new byte[64];
        Assert.True(await body.ReadAsync(buf) > 0); // it is sending
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Post, LocalAuth.LogoutAllPath, WithHeader(LocalAuth.Header, LocalKey))).Status);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { while (await body.ReadAsync(buf, timeout.Token) > 0) { } }
        catch (Exception ex) when (ex is IOException or HttpRequestException) { } // cut off: as wanted
        catch (OperationCanceledException) { Assert.Fail("the stream went on after the sign-out"); }
    }

    [Fact]
    public async Task SigningOutClosesAWebSocketAsAPolicyViolation()
    {
        var (session, _) = await SignIn();
        using var ws = new System.Net.WebSockets.ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_local}/api/test-socket?s={session}"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Post, LocalAuth.LogoutAllPath, WithHeader(LocalAuth.Header, LocalKey))).Status);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var result = await ws.ReceiveAsync(new byte[16], timeout.Token);
        Assert.Equal(System.Net.WebSockets.WebSocketMessageType.Close, result.MessageType);
        Assert.Equal(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, ws.CloseStatus);
        // and a socket without a session (or with an ended one) is not let in
        using var refused = new System.Net.WebSockets.ClientWebSocket();
        await Assert.ThrowsAnyAsync<System.Net.WebSockets.WebSocketException>(() =>
            refused.ConnectAsync(new Uri($"ws://127.0.0.1:{_local}/api/test-socket?s={session}"), CancellationToken.None));
    }

    [Fact]
    public async Task ALoginLinkExpiresAfterTenMinutes()
    {
        var link = new Uri(_auth!.LoginUrl());
        _now += LocalAuth.CodeLifetime + TimeSpan.FromSeconds(1);
        var (status, body, res) = await Local(HttpMethod.Get, link.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("settings page", body);
        Assert.Null(CookieFrom(res));
        // one made now works
        Assert.Equal(HttpStatusCode.Redirect, (await Local(HttpMethod.Get, new Uri(_auth.LoginUrl()).PathAndQuery)).Status);
    }

    [Theory]
    [InlineData("bad")]
    [InlineData("1780315200.AAAA")]
    [InlineData("")]
    public async Task ALoginLinkWithABadSignatureIsRefused(string code)
    {
        var (status, _, res) = await Local(HttpMethod.Get, "/?k=" + Uri.EscapeDataString(code));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(CookieFrom(res));
        // signed with another key
        var other = LocalAuth.LoginUrl("another-key-0123456789abcdef0123456789abc", _local, _now);
        var (otherStatus, _, otherRes) = await Local(HttpMethod.Get, new Uri(other).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, otherStatus);
        Assert.Null(CookieFrom(otherRes));
    }

    [Fact]
    public async Task SigningInWithTheKeySetsTheCookieAndAWrongKeyDoesNot()
    {
        var bad = await Local(HttpMethod.Post, LocalAuth.LoginPath, content: new StringContent("{\"key\":\"wrong\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, bad.Status);
        Assert.Null(CookieFrom(bad.Response));
        Assert.Contains("local-key", bad.Body);
        var good = await Local(HttpMethod.Post, LocalAuth.LoginPath, content: new StringContent("{\"key\":\" " + LocalKey + "\\n\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, good.Status);
        Assert.NotNull(CookieFrom(good.Response));
        Assert.Contains("\"session\":", good.Body);
        // a body larger than a key needs is not read
        var large = await Local(HttpMethod.Post, LocalAuth.LoginPath, content: new StringContent("{\"key\":\"" + new string('a', 2000) + "\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.Status);
    }

    [Fact]
    public async Task WrongKeysAreLimitedToTenAMinuteButTheRightOneAlwaysGetsIn()
    {
        StringContent Key(string k) => new("{\"key\":\"" + k + "\"}");
        for (var i = 0; i < LocalAuth.LoginsPerMinute; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, LocalAuth.LoginPath, content: Key("wrong"))).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Local(HttpMethod.Post, LocalAuth.LoginPath, content: Key("wrong"))).Status);
        // another local process filling the limit does not keep the user out
        var right = await Local(HttpMethod.Post, LocalAuth.LoginPath, content: Key(LocalKey));
        Assert.Equal(HttpStatusCode.OK, right.Status);
        Assert.Contains("\"session\":", right.Body);
        _now += TimeSpan.FromMinutes(1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, LocalAuth.LoginPath, content: Key("wrong"))).Status);
    }

    [Fact]
    public async Task SigningOutAllBrowsersEndsEverySession()
    {
        var (first, _) = await SignIn();
        var (second, _) = await SignIn();
        Assert.NotEqual(first, second); // each sign-in is a session of its own, not a value made from the key
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Get, "/api/settings", WithSession(second))).Status);
        // not without the key or a session
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Post, LocalAuth.LogoutAllPath)).Status);
        var (status, _, res) = await Local(HttpMethod.Post, LocalAuth.LogoutAllPath, WithSession(first));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("max-age=0", CookieFrom(res), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings", WithSession(first))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings", WithSession(second))).Status);
        // the key itself still works
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Get, "/api/settings", WithHeader(LocalAuth.Header, LocalKey))).Status);
    }

    [Fact]
    public async Task WithoutTheKeyARequestCannotPassItselfOffAsThePhone()
    {
        var device = "nokey" + Guid.NewGuid().ToString("N")[..20];
        void AsPhone(HttpRequestMessage m) { m.Headers.Add("X-PhoneBox-Device", device); m.Headers.Add("X-PhoneBox-Model", "Pixel"); }
        // open paths and a webhook with its own key are let in, but do not count as the phone
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Get, "/favicon.ico", AsPhone)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Post, "/api/push/t?token=" + WebhookKey, AsPhone, new StringContent("1"))).Status);
        Assert.DoesNotContain(PhoneRegistry.All(), p => p.Id == device);
        Assert.Equal(HttpStatusCode.OK, (await Local(HttpMethod.Get, "/favicon.ico", m => { AsPhone(m); m.Headers.Add(LocalAuth.Header, LocalKey); })).Status);
        Assert.Contains(PhoneRegistry.All(), p => p.Id == device);
    }

    [Fact]
    public async Task ARefusedHookGetsAnEmptyBody()
    {
        var (status, body, _) = await Local(HttpMethod.Post, "/api/hooks/cursor/permission", content: new StringContent("{}"));
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("", body); // a hook prints what it gets: nothing, so it falls back as with the agent closed
    }

    // ---- the phone's ports ----

    [Fact]
    public async Task TheUsbPortWithThePhonesKeyIsAccepted()
    {
        Assert.Equal(HttpStatusCode.OK, await Post("usb", UsbKey, "over USB"));
        Assert.Equal("over USB", _pb.Text);
        using var res = await OpenStream("usb", UsbKey);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task TheWifiPortWithThePairedKeyIsAccepted()
    {
        Assert.Equal(HttpStatusCode.OK, await Post("wifi", WifiKey, "over Wi-Fi"));
        Assert.Equal("over Wi-Fi", _pb.Text);
        using var res = await OpenStream("wifi", WifiKey);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("usb", null, HttpStatusCode.Unauthorized)]
    [InlineData("usb", "wrong", HttpStatusCode.Unauthorized)]
    [InlineData("usb", WifiKey, HttpStatusCode.Unauthorized)]       // the Wi-Fi key does not open USB
    [InlineData("wifi", null, HttpStatusCode.Forbidden)]
    [InlineData("wifi", "wrong", HttpStatusCode.Forbidden)]
    [InlineData("wifi", UsbKey, HttpStatusCode.Forbidden)]          // nor the USB key Wi-Fi
    [InlineData("wifi", WebhookKey, HttpStatusCode.Forbidden)]      // the webhook key opens only the webhook paths
    public async Task AWrongKeyIsRefused(string via, string? key, HttpStatusCode expected)
    {
        Assert.Equal(expected, await Post(via, key));
        using var res = await OpenStream(via, key);
        Assert.Equal(expected, res.StatusCode);
        Assert.Equal(0, _pb.Writes);
    }

    // ---- an open stream whose key stops being valid ----

    /// <summary>Reads the stream until the agent ends it; fails if it is still open after a few seconds.</summary>
    private static async Task<string> UntilEnded(HttpResponseMessage res)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await using var body = await res.Content.ReadAsStreamAsync(timeout.Token);
        var text = new StringBuilder();
        var buf = new byte[4096];
        try
        {
            int n;
            while ((n = await body.ReadAsync(buf, timeout.Token)) > 0) text.Append(Encoding.UTF8.GetString(buf, 0, n));
        }
        catch (OperationCanceledException) { Assert.Fail("the stream stayed open"); }
        return text.ToString();
    }

    /// <summary>The stream is open (the agent has started its loop and its key check) before the test changes anything.</summary>
    private static async Task Opened(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        await Task.Delay(100);
    }

    [Fact]
    public async Task AWifiStreamEndsWhenANewWifiKeyIsMade()
    {
        using var res = await OpenStream("wifi", WifiKey);
        await Opened(res);
        WriteConfig(wifiOn: true, wifiKey: "a-new-key-0123456789abcdef0123456789abcd", clipboard: true);
        var text = await UntilEnded(res);
        Assert.StartsWith(BridgeApi.PingFrame, text);
    }

    [Fact]
    public async Task AWifiStreamEndsWhenWifiIsTurnedOff()
    {
        using var res = await OpenStream("wifi", WifiKey);
        await Opened(res);
        WriteConfig(wifiOn: false, wifiKey: WifiKey, clipboard: true);
        await UntilEnded(res);
    }

    [Fact]
    public async Task AUsbStreamEndsWhenThePhonesKeyIsForgotten()
    {
        using var res = await OpenStream("usb", UsbKey);
        await Opened(res);
        _usb!.Forget("serial1");
        await UntilEnded(res);
    }

    [Fact]
    public async Task AStreamWithAValidKeyStaysOpenAndHearsTheMac()
    {
        using var res = await OpenStream("wifi", WifiKey);
        await Opened(res);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await using var body = await res.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(body);
        _stream.Publish("clipboard", "copied on the Mac", null);
        var lines = new List<string>();
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            lines.Add(line);
            if (line.StartsWith("data:", StringComparison.Ordinal)) break;
        }
        Assert.Contains("id: 1", lines);
        Assert.Contains("event: clipboard", lines);
        Assert.Contains("data: {\"seq\":1,\"text\":\"copied on the Mac\"}", lines);
        WriteConfig(wifiOn: true, wifiKey: WifiKey, clipboard: false);
        await reader.ReadToEndAsync(timeout.Token); // the switch must close the connection
    }

    // ---- a key per phone (S6) ----

    private async Task<(HttpStatusCode Status, string Body)> WifiAs(HttpMethod method, string path, string? key, string? device = null,
        string? model = null)
    {
        using var m = Message(method, Url("wifi", path), key);
        if (device is not null) m.Headers.Add("X-PhoneBox-Device", device);
        if (model is not null) m.Headers.Add("X-PhoneBox-Model", model);
        if (method == HttpMethod.Post) m.Content = new ByteArrayContent([]);
        using var res = await _http!.SendAsync(m);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    /// <summary>Reads a cut-off stream to its end (an abort or a clean end); fails if it is still open after a few seconds.</summary>
    private static async Task UntilCutOff(Stream body)
    {
        var buf = new byte[256];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { while (await body.ReadAsync(buf, timeout.Token) > 0) { } }
        catch (Exception ex) when (ex is IOException or HttpRequestException) { } // cut off: as wanted
        catch (OperationCanceledException) { Assert.Fail("the stream stayed open"); }
    }

    [Fact]
    public async Task EachPhonesKeyWorksAndRevokingOneLeavesTheOthers()
    {
        var a = _phones.Issue("phoneA", "Pixel 8", "usb", PhoneKeys.Replace.None)!.Value;
        var b = _phones.Issue("phoneB", "Galaxy Tab", "code", PhoneKeys.Replace.None)!.Value;
        Assert.NotEqual(a.Key, b.Key);
        Assert.Equal((HttpStatusCode.OK, "phoneA"), await WifiAs(HttpMethod.Get, "/api/state/device", a.Key, device: "x"));
        Assert.Equal((HttpStatusCode.OK, "phoneB"), await WifiAs(HttpMethod.Get, "/api/state/device", b.Key, device: "x"));
        Assert.Equal(HttpStatusCode.OK, await Post("wifi", a.Key, "from A"));

        Assert.Equal(PhoneKeys.Revoked.Done, _phones.Revoke(a.Phone.Id));
        // the revoked key is refused at once, everywhere on the Wi-Fi port; the other phone does not notice
        Assert.Equal(HttpStatusCode.Forbidden, (await WifiAs(HttpMethod.Get, "/api/state/device", a.Key)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, await Post("wifi", a.Key, "from A again"));
        Assert.Equal(HttpStatusCode.Forbidden, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", a.Key)).Status);
        Assert.Equal((HttpStatusCode.OK, "phoneB"), await WifiAs(HttpMethod.Get, "/api/state/device", b.Key, device: "x"));
        Assert.Equal(PhoneKeys.Revoked.NotFound, _phones.Revoke(a.Phone.Id));
        // a phone's key opens neither the local port nor USB
        Assert.Equal(HttpStatusCode.Unauthorized, (await Local(HttpMethod.Get, "/api/settings", WithHeader("Authorization", "Bearer " + b.Key))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, await Post("usb", b.Key));
    }

    [Fact]
    public async Task TheDeviceIdComesFromTheKeyNotFromTheRequest()
    {
        var a = _phones.Issue("phoneA", "Pixel 8", "usb", PhoneKeys.Replace.None)!.Value;
        // a phone naming another phone's id is still itself: its pages and widget rights follow its key
        Assert.Equal((HttpStatusCode.OK, "phoneA"), await WifiAs(HttpMethod.Get, "/api/state/device", a.Key, device: "phoneB"));
        // a key cannot be made without a device id: the phone's pages and name are kept under it, never under a made-up one
        Assert.Throws<ArgumentException>(() => _phones.Issue(null!, null, "code", PhoneKeys.Replace.None));
        // the old shared key carries no record, so its id stays the one the phone sends (as before, during the move)
        Assert.Equal((HttpStatusCode.OK, "legacy1"), await WifiAs(HttpMethod.Get, "/api/state/device", WifiKey, device: "legacy1"));
        // and the use is noted for Settings
        Assert.NotNull(_phones.All().Single(p => p.Id == a.Phone.Id).LastSeen);
    }

    [Fact]
    public async Task ARequestThatNamesNoDeviceDoesNotOverwriteThePhonesEntry()
    {
        // the trackpad's WebSocket upgrade sends neither a device id nor a model
        var a = _phones.Issue("trackpadPhone1", "Pixel 8", "usb", PhoneKeys.Replace.None)!.Value;
        Assert.Equal((HttpStatusCode.OK, "trackpadPhone1"), await WifiAs(HttpMethod.Get, "/api/state/device", a.Key, device: "x", model: "Pixel 8"));
        Assert.Equal("Pixel 8", PhoneRegistry.All().Single(p => p.Id == "trackpadPhone1").Model);
        Assert.Equal((HttpStatusCode.OK, ""), await WifiAs(HttpMethod.Get, "/api/state/device", a.Key));
        Assert.Equal("Pixel 8", PhoneRegistry.All().Single(p => p.Id == "trackpadPhone1").Model);
    }

    [Fact]
    public async Task RevokingAKeyEndsThatPhonesOpenStreams()
    {
        var a = _phones.Issue("phoneA", "Pixel 8", "usb", PhoneKeys.Replace.None)!.Value;
        var b = _phones.Issue("phoneB", "Pixel 9", "usb", PhoneKeys.Replace.None)!.Value;
        // the live stream (which does not check its key again on its own) and the bridge stream (which does)
        using var live = await _http!.SendAsync(Message(HttpMethod.Get, Url("wifi", "/api/stream/test"), a.Key), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        using var other = await _http!.SendAsync(Message(HttpMethod.Get, Url("wifi", "/api/stream/test"), b.Key), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        using var bridge = await OpenStream("wifi", a.Key);
        await Opened(bridge);
        await using var liveBody = await live.Content.ReadAsStreamAsync();
        await using var otherBody = await other.Content.ReadAsStreamAsync();
        Assert.True(await liveBody.ReadAsync(new byte[16]) > 0); // it is sending

        Assert.Equal(PhoneKeys.Revoked.Done, _phones.Revoke(a.Phone.Id));
        await UntilCutOff(liveBody);
        await UntilCutOff(await bridge.Content.ReadAsStreamAsync()); // cut off by the gate, or ended by its own key check
        // the other phone's stream goes on
        using var stillThere = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.True(await otherBody.ReadAsync(new byte[64], stillThere.Token) > 0);
    }

    [Fact]
    public async Task RevokingAKeyClosesThatPhonesWebSocket()
    {
        var a = _phones.Issue("phoneA", "Pixel 8", "usb", PhoneKeys.Replace.None)!.Value;
        var thumbprint = _cert!.Thumbprint;
        using var ws = new System.Net.WebSockets.ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + a.Key);
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && cert.GetCertHashString() == thumbprint;
        await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{_wifi}/api/trackpad/test"), CancellationToken.None);
        Assert.Equal(PhoneKeys.Revoked.Done, _phones.Revoke(a.Phone.Id));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var result = await ws.ReceiveAsync(new byte[16], timeout.Token);
        Assert.Equal(System.Net.WebSockets.WebSocketMessageType.Close, result.MessageType);
    }

    [Fact]
    public async Task ThePhoneOnTheSharedKeyTradesItForAKeyOfItsOwn()
    {
        // a phone paired before this version: the shared key still works
        Assert.Equal((HttpStatusCode.OK, "oldphone"), await WifiAs(HttpMethod.Get, "/api/state/device", WifiKey, device: "oldphone"));
        var (status, body) = await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey, device: "oldphone", model: "Pixel 6");
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var own = doc.RootElement.GetProperty("token").GetString()!;
        Assert.Equal("phone", doc.RootElement.GetProperty("key").GetString());
        Assert.NotEqual(WifiKey, own);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", own); // 32 random bytes
        // the new key works and is that phone
        Assert.Equal((HttpStatusCode.OK, "oldphone"), await WifiAs(HttpMethod.Get, "/api/state/device", own, device: "somebody"));
        var record = Assert.Single(_phones.All());
        Assert.Equal(("oldphone", "Pixel 6", "upgrade"), (record.Device, record.Model, record.Via));
        // once is enough: with its own key the answer is 409, so the app knows
        Assert.Equal(HttpStatusCode.Conflict, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", own)).Status);
        // nobody else gets a key this way: no key, the webhook key, a USB key
        Assert.Equal(HttpStatusCode.Forbidden, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WebhookKey)).Status);
        using (var m = Message(HttpMethod.Post, Url("usb", "/api/pair/upgrade"), UsbKey))
        {
            m.Content = new ByteArrayContent([]);
            using var res = await _http!.SendAsync(m);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }
        Assert.Single(_phones.All());
    }

    [Fact]
    public async Task AnUpgradeAskedAgainBeforeItsKeyWasUsedLeavesOneKey()
    {
        // the first answer was lost on the way: the app asks again later
        Assert.Equal(HttpStatusCode.OK, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey, device: "oldphone")).Status);
        var (_, body) = await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey, device: "oldphone");
        var own = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!;
        Assert.Single(_phones.All());
        // once used, the phone gets no other key this way (it would be a second lasting key under its name), and the one
        // it uses stays
        Assert.Equal(HttpStatusCode.OK, (await WifiAs(HttpMethod.Get, "/api/state/device", own)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey, device: "oldphone")).Status);
        Assert.Single(_phones.All());
        Assert.Equal(HttpStatusCode.OK, (await WifiAs(HttpMethod.Get, "/api/state/device", own)).Status);
    }

    [Fact]
    public async Task TheSharedKeyCannotMintKeysWithoutLimit()
    {
        // no device id: nothing to bind the key to
        Assert.Equal(HttpStatusCode.BadRequest, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey, device: "x-y")).Status);
        // a device that uses a key it got over USB or by QR code gets no second one this way
        var usbPhone = _phones.Issue("usbphone", null, "usb", PhoneKeys.Replace.None)!.Value;
        Assert.Equal(HttpStatusCode.OK, (await WifiAs(HttpMethod.Get, "/api/state/device", usbPhone.Key)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey, device: "usbphone")).Status);
        // traded keys have a limit of their own, below the one for all phones
        for (var i = 0; i < PhoneKeys.MaxUpgradeKeys; i++)
            Assert.Equal(HttpStatusCode.OK, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey, device: "minted" + i)).Status);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey, device: "minted99")).Status);
        Assert.Equal(PhoneKeys.MaxUpgradeKeys, _phones.All().Count(p => p.Via == "upgrade"));
        // and pairing over USB still has room
        Assert.NotNull(_phones.Issue("another", null, "usb", PhoneKeys.Replace.None));
        // turning the shared key off revokes the traded keys never used; a traded key in use stays (Settings lists it)
        var (_, body) = await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey, device: "minted3"); // replaces its unused one
        var used = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await WifiAs(HttpMethod.Get, "/api/state/device", used)).Status);
        WriteConfig(wifiOn: true, wifiKey: WifiKey, clipboard: true, acceptSharedKey: false);
        _phones.SettingsSaved(_store.Get().Lan);
        Assert.Equal(["minted3"], _phones.All().Where(p => p.Via == "upgrade").Select(p => p.Device));
        Assert.Equal(HttpStatusCode.OK, (await WifiAs(HttpMethod.Get, "/api/state/device", used)).Status);
    }

    [Fact]
    public async Task TurningTheSharedKeyOffRefusesItAndEndsWhatItHasOpen()
    {
        var a = _phones.Issue("phoneA", "Pixel 8", "usb", PhoneKeys.Replace.None)!.Value;
        using var live = await _http!.SendAsync(Message(HttpMethod.Get, Url("wifi", "/api/stream/test"), WifiKey), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        await using var body = await live.Content.ReadAsStreamAsync();
        Assert.True(await body.ReadAsync(new byte[16]) > 0);

        WriteConfig(wifiOn: true, wifiKey: WifiKey, clipboard: true, acceptSharedKey: false);
        _phones.SettingsSaved(_store.Get().Lan); // as the settings save does
        await UntilCutOff(body);
        Assert.Equal(HttpStatusCode.Forbidden, (await WifiAs(HttpMethod.Get, "/api/state/device", WifiKey)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await WifiAs(HttpMethod.Post, "/api/pair/upgrade", WifiKey)).Status);
        // phones with their own key carry on
        Assert.Equal((HttpStatusCode.OK, "phoneA"), await WifiAs(HttpMethod.Get, "/api/state/device", a.Key, device: "x"));
    }

    [Fact]
    public async Task ANewSharedKeyUnpairsEveryPhone()
    {
        var a = _phones.Issue("phoneA", "Pixel 8", "usb", PhoneKeys.Replace.None)!.Value;
        Assert.Equal(HttpStatusCode.OK, (await WifiAs(HttpMethod.Get, "/api/state/device", a.Key)).Status);
        // "New key (unpair phones)", saved
        WriteConfig(wifiOn: true, wifiKey: "a-new-key-0123456789abcdef0123456789abcd", clipboard: true);
        _phones.SettingsSaved(_store.Get().Lan);
        Assert.Equal(HttpStatusCode.Forbidden, (await WifiAs(HttpMethod.Get, "/api/state/device", a.Key)).Status);
        Assert.Empty(_phones.All());
    }

    [Fact]
    public async Task NoPhoneKeyIsStoredInPlainText()
    {
        var a = _phones.Issue("phoneA", "Pixel 8", "usb", PhoneKeys.Replace.None)!.Value;
        var b = _phones.Issue("phoneB", "Pixel 9", "code", PhoneKeys.Replace.None)!.Value;
        Assert.Equal(HttpStatusCode.OK, (await WifiAs(HttpMethod.Get, "/api/state/device", a.Key)).Status); // writes "last seen"
        var files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".pfx", StringComparison.Ordinal)).ToList();
        Assert.Contains(files, f => Path.GetFileName(f) == PhoneKeys.FileName);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain(a.Key, text);
            Assert.DoesNotContain(b.Key, text);
        }
        var stored = File.ReadAllText(Path.Combine(_root, PhoneKeys.FileName));
        Assert.Contains(PhoneKeys.HashOf(a.Key), stored);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_root, PhoneKeys.FileName)));
        // what is stored is enough: the agent knows both phones again after a restart
        var restarted = new PhoneKeys(_root);
        Assert.Equal(a.Phone.Id, restarted.FindKey(a.Key)?.Id);
        Assert.Equal("phoneB", restarted.FindKey(b.Key)?.Device);
        Assert.NotNull(restarted.FindKey(a.Key)?.LastSeen);
    }
}
