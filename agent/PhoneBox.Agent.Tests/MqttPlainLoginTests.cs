using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// TLS by default, and no user name or password in clear text to a broker outside a private network (S8). The host
/// names here are answered by a stand-in lookup, so nothing reaches a name server or a broker outside the machine: a
/// refused login is refused before any connection is made.
/// </summary>
public sealed class MqttPlainLoginTests : IDisposable
{
    private const string User = "bob-mqtt-user", Password = "plain-Secret-Mqtt";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"phonebox-mqtt-plain-{Guid.NewGuid():N}");

    public MqttPlainLoginTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static MqttConfig Config(string host, int port, bool tls = false, string? user = User, string? password = Password, string transport = "tcp") => new()
    {
        Enabled = true, Host = host, Port = port, Tls = tls, Username = user, Password = password, Transport = transport,
        ClientId = "phonebox-plain-test",
    };

    /// <summary>
    /// A lookup that answers every name with these addresses and counts how often it was asked; this computer's local
    /// networks are <see cref="OnLink"/> (none unless set), so the machine running the tests decides nothing.
    /// </summary>
    private sealed class FakeDns(params string[] addresses)
    {
        public int Calls;
        public List<MqttConnection.OnLinkPrefix> OnLink { get; } = [];
        public Task<IPAddress[]> Lookup(string host, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(addresses.Select(IPAddress.Parse).ToArray());
        }
        public MqttNetwork Network => new() { Lookup = Lookup, OnLinkPrefixes = () => OnLink };
    }

    private static MqttConnection.OnLinkPrefix Prefix(string address, int length) => new(IPAddress.Parse(address), length);

    private static Task<MqttTestResult> Test(MqttConfig cfg, FakeDns dns) =>
        MqttConnection.TestAsync(MqttConfig.ForTest(cfg, new MqttConfig()), CancellationToken.None, dns.Network);

    // ---------------------------------------------------------------- defaults

    [Fact]
    public void ANewSetupUsesTlsOnItsPort()
    {
        var c = new MqttConfig();
        Assert.True(c.Tls);
        Assert.Equal(8883, c.Port);
        Assert.True(new AgentConfig().Mqtt.Tls);
    }

    [Theory]
    [InlineData("config.default.json")]
    [InlineData("config.default.linux.json")]
    [InlineData("config.default.macos.json")]
    public void TheDefaultSettingsFilesUseTls(string name)
    {
        using var stream = typeof(AgentConfig).Assembly.GetManifestResourceStream(name)!;
        var cfg = JsonSerializer.Deserialize<AgentConfig>(stream, ConfigStore.ReadOpts)!;
        Assert.True(cfg.Mqtt.Tls);
        Assert.Equal(8883, cfg.Mqtt.Port);
    }

    [Fact]
    public void ASavedPlainSetupKeepsItsSettings()
    {
        // an existing broker without TLS is not switched over behind the user's back: it would stop connecting
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, """{ "mqtt": { "enabled": true, "host": "broker.lan", "port": 1883, "tls": false } }""");
        var mqtt = new ConfigStore(path).Get().Mqtt;
        Assert.False(mqtt.Tls);
        Assert.Equal(1883, mqtt.Port);
    }

    // ---------------------------------------------------------------- which addresses count as private

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]
    [InlineData("::1")]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.1")]
    [InlineData("192.168.255.255")]
    [InlineData("169.254.0.1")]       // link-local
    [InlineData("169.254.255.255")]
    [InlineData("100.64.0.1")]        // Tailscale (CGNAT)
    [InlineData("100.127.255.255")]
    [InlineData("fc00::1")]           // unique local
    [InlineData("fd7a:115c:a1e0::1")] // Tailscale's IPv6 range is unique local too
    [InlineData("fdff:ffff::1")]
    [InlineData("fe80::1")]           // link-local
    [InlineData("fe80::1%2")]
    [InlineData("::ffff:192.168.1.5")] // IPv4-mapped
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:100.100.1.1")]
    public void PrivateAddressesMayGetAPlainLogin(string address) =>
        Assert.True(MqttConnection.IsPrivateNetwork(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("9.255.255.255")]     // just below 10/8
    [InlineData("11.0.0.0")]          // just above
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("192.167.255.255")]
    [InlineData("192.169.0.0")]
    [InlineData("169.253.255.255")]
    [InlineData("169.255.0.0")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.0")]
    [InlineData("203.0.113.5")]       // documentation addresses are not a private network
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("fbff:ffff::1")]      // just below fc00::/7
    [InlineData("fe00::1")]           // just above
    [InlineData("fec0::1")]           // the old site-local range
    [InlineData("ff02::1")]
    [InlineData("::")]
    [InlineData("::ffff:8.8.8.8")]    // IPv4-mapped public
    [InlineData("::ffff:172.32.0.1")]
    [InlineData("64:ff9b::a00:1")]    // NAT64 of 10.0.0.1: leaves through a gateway
    public void OtherAddressesAreTheInternet(string address) =>
        Assert.False(MqttConnection.IsPrivateNetwork(IPAddress.Parse(address)));

    // ---------------------------------------------------------------- connecting

    [Fact]
    public async Task ALoginToAPublicAddressWithoutTlsIsRefusedBeforeConnecting()
    {
        using var broker = await MqttTestBroker.StartAsync(user: User, password: Password);
        // the broker is on this computer: without the check, "localhost" would reach it with the login
        var dns = new FakeDns("8.8.8.8");
        var result = await Test(Config("localhost", broker.Port), dns);
        Assert.Equal(new MqttTestResult(false, MqttConnection.CredentialsNeedTls), result);
        Assert.Equal(1, dns.Calls);
        Assert.Empty(broker.ClientIds); // no CONNECT was sent
        Assert.Empty(broker.Logins);
        foreach (var secret in new[] { Password, User, "localhost" }) Assert.DoesNotContain(secret, JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task ANameWithOnePublicAddressAmongPrivateOnesIsRefused()
    {
        using var broker = await MqttTestBroker.StartAsync(user: User, password: Password);
        var result = await Test(Config("localhost", broker.Port), new FakeDns("192.168.1.2", "127.0.0.1", "8.8.8.8"));
        Assert.Equal(new MqttTestResult(false, MqttConnection.CredentialsNeedTls), result);
        Assert.Empty(broker.ClientIds);
    }

    [Fact]
    public async Task APlainWebSocketFollowsTheSameRule()
    {
        // refused before any connection, so no WebSocket bridge is needed: nothing listens on the port
        var result = await Test(Config("broker.example", MqttTestBroker.FreePort(), transport: "websocket"), new FakeDns("2001:4860:4860::8888"));
        Assert.Equal(new MqttTestResult(false, MqttConnection.CredentialsNeedTls), result);
    }

    [Fact]
    public async Task APublicIpAddressNeedsNoLookupToBeRefused()
    {
        var dns = new FakeDns("127.0.0.1");
        var result = await Test(Config("198.51.100.7", 1883), dns);
        Assert.Equal(new MqttTestResult(false, MqttConnection.CredentialsNeedTls), result);
        Assert.Equal(0, dns.Calls);
    }

    [Fact]
    public async Task ALoginToAPrivateAddressWithoutTlsConnects()
    {
        using var broker = await MqttTestBroker.StartAsync(user: User, password: Password);
        Assert.Equal(new MqttTestResult(true, null), await Test(Config("localhost", broker.Port), new FakeDns("10.1.2.3", "fd00::5")));
        Assert.Contains((User, Password), broker.Logins);
        // the broker on this computer, by its address: the existing tests' setup, which must keep working
        Assert.Equal(new MqttTestResult(true, null), await Test(Config("127.0.0.1", broker.Port), new FakeDns()));
    }

    [Fact]
    public async Task WithoutALoginAPlainConnectionIsNotChecked()
    {
        using var broker = await MqttTestBroker.StartAsync();
        var dns = new FakeDns("8.8.8.8");
        Assert.Equal(new MqttTestResult(true, null), await Test(Config("localhost", broker.Port, user: null, password: null), dns));
        Assert.Equal(0, dns.Calls);
        Assert.Single(broker.ClientIds);
    }

    [Fact]
    public async Task WithTlsALoginGoesAnywhere()
    {
        using var cert = MqttTestBroker.Certificate();
        using var broker = await MqttTestBroker.StartAsync(cert, User, Password);
        var cfg = Config("localhost", broker.Port, tls: true);
        cfg.PinnedFingerprint = MqttTestBroker.Fingerprint(cert);
        var dns = new FakeDns("8.8.8.8");
        Assert.Equal(new MqttTestResult(true, null), await Test(cfg, dns));
        Assert.Equal(0, dns.Calls);
        Assert.Contains((User, Password), broker.Logins);
    }

    [Fact]
    public async Task ANameThatDoesNotResolveIsADnsError()
    {
        var gone = await MqttConnection.TestAsync(MqttConfig.ForTest(Config("broker.example", 1883), new MqttConfig()), CancellationToken.None,
            new MqttNetwork { Lookup = (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)), OnLinkPrefixes = () => [] });
        Assert.Equal(new MqttTestResult(false, "dns"), gone);
        Assert.Equal(new MqttTestResult(false, "dns"), await Test(Config("broker.example", 1883), new FakeDns()));
    }

    [Fact]
    public async Task TheConnectionReportsTheRefusalAsAKind()
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { mqtt = Config("198.51.100.7", 1883) }, ConfigStore.WriteOpts));
        var log = new ListLogger<MqttConnection>();
        var connection = new MqttConnection(new ConfigStore(path), log);
        await connection.StartAsync(CancellationToken.None);
        try
        {
            MqttStatus status = connection.Status;
            for (var i = 0; i < 200 && status.State != MqttConnection.Error; i++) { await Task.Delay(50); status = connection.Status; }
            Assert.Equal(new MqttStatus(MqttConnection.Error, null, MqttConnection.CredentialsNeedTls), status);
        }
        finally { await connection.StopAsync(CancellationToken.None); }
        var text = string.Join("\n", log.Lines);
        Assert.Contains(MqttConnection.CredentialsNeedTls, text);
        foreach (var secret in new[] { Password, User, "198.51.100.7" }) Assert.DoesNotContain(secret, text);
    }

    // ---------------------------------------------------------------- this computer's own local network

    [Theory]
    [InlineData("2001:db8:1:2::abcd", true)]   // in the attached /64 (a home network's global IPv6 prefix)
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", true)]
    [InlineData("2001:db8:1:3::1", false)]     // the next /64: behind a router
    [InlineData("2001:db9:1:2::abcd", false)]
    [InlineData("203.0.113.77", true)]         // a public IPv4 network the computer is attached to
    [InlineData("203.0.114.1", false)]
    [InlineData("::ffff:203.0.113.9", true)]   // IPv4-mapped
    [InlineData("198.51.100.1", false)]        // only a /8 claims it, which is no local network
    [InlineData("8.8.8.8", false)]             // a /0 would claim everything: ignored
    [InlineData("2a00:1450::1", false)]        // so would ::/0
    [InlineData("2001:db8:5::1", true)]        // the computer's own address (/128)
    [InlineData("2001:db8:5::2", false)]
    [InlineData("100.100.5.5", true)]          // /20 inside 100.64/10 (on-link, though its range allows it anyway)
    public void TheComputersOwnNetworksCountAsLocal(string address, bool onLink)
    {
        MqttConnection.OnLinkPrefix[] prefixes =
        [
            Prefix("2001:db8:1:2::10", 64), Prefix("203.0.113.5", 24), Prefix("198.51.100.5", 8),
            Prefix("8.8.4.4", 0), Prefix("2a00::1", 0), Prefix("2001:db8:5::1", 128), Prefix("100.100.1.1", 20),
        ];
        Assert.Equal(onLink, MqttConnection.IsOnLink(IPAddress.Parse(address), prefixes));
    }

    [Fact]
    public async Task ADualStackLanBrokerWithAGlobalIpv6AddressConnects()
    {
        // a broker.local that resolves to its private IPv4 address and to a global IPv6 one from the home network's prefix
        using var broker = await MqttTestBroker.StartAsync(user: User, password: Password);
        var dns = new FakeDns("192.168.1.10", "2001:db8:1:2::abcd");
        dns.OnLink.Add(Prefix("2001:db8:1:2::10", 64));
        Assert.Equal(new MqttTestResult(true, null), await Test(Config("localhost", broker.Port), dns));
        Assert.Contains((User, Password), broker.Logins);
    }

    [Fact]
    public async Task AGlobalIpv6AddressOutsideTheLocalNetworksIsRefused()
    {
        using var broker = await MqttTestBroker.StartAsync(user: User, password: Password);
        var dns = new FakeDns("192.168.1.10", "2001:db8:9:9::abcd");
        dns.OnLink.Add(Prefix("2001:db8:1:2::10", 64));
        Assert.Equal(new MqttTestResult(false, MqttConnection.CredentialsNeedTls), await Test(Config("localhost", broker.Port), dns));
        Assert.Empty(broker.ClientIds);
    }

    [Fact]
    public void TheComputersInterfacesCanBeRead()
    {
        // whatever this machine has: the list is readable and loopback is left out (its range allows it anyway)
        var prefixes = MqttConnection.SystemOnLinkPrefixes();
        Assert.DoesNotContain(prefixes, p => IPAddress.IsLoopback(p.Address));
    }

    // ---------------------------------------------------------------- the WebSocket and HTTP proxies

    [Fact]
    public void APlainWebSocketLoginGoesDirectAndWssKeepsTheSystemProxy()
    {
        var plain = MqttConfig.Normalized(Config("192.168.1.10", 9001, transport: "websocket"));
        var options = MqttConnection.Options(plain, "", new MqttTrust(plain));
        // proxy options without an address: no proxy at all, not the system's
        var ws = Assert.IsType<MQTTnet.MqttClientWebSocketOptions>(options.ChannelOptions);
        Assert.NotNull(ws.ProxyOptions);
        Assert.True(string.IsNullOrEmpty(ws.ProxyOptions.Address));
        // TLS seals the login end to end, so a proxy only relays the tunnel; without a login there is nothing to read
        foreach (var other in new[] { Config("192.168.1.10", 9001, tls: true, transport: "websocket"), Config("192.168.1.10", 9001, user: null, password: null, transport: "websocket") })
        {
            var o = MqttConnection.Options(MqttConfig.Normalized(other), "", new MqttTrust(other));
            Assert.Null(Assert.IsType<MQTTnet.MqttClientWebSocketOptions>(o.ChannelOptions).ProxyOptions);
        }
    }
}

/// <summary>
/// A plain ws:// login with an HTTP proxy set for the whole process: the proxy must not see it. It changes the process's
/// default proxy, so it runs on its own.
/// </summary>
[CollectionDefinition("Process HTTP proxy", DisableParallelization = true)]
public sealed class ProcessHttpProxyCollection;

[Collection("Process HTTP proxy")]
public sealed class MqttWebSocketProxyTests
{
    private const string User = "proxy-mqtt-user", Password = "proxy-Secret-Mqtt";

    /// <summary>A proxy that records what reaches it and then hangs up, and the system proxy setting that points at it.</summary>
    private sealed class FakeProxy : IWebProxy, IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<byte> _received = [];
        public int Connections;
        public FakeProxy()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(); } catch (Exception) { return; }
                    Interlocked.Increment(ref Connections);
                    using (client)
                    {
                        var buffer = new byte[4096];
                        try
                        {
                            client.ReceiveTimeout = 1000;
                            var n = await client.GetStream().ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
                            lock (_received) _received.AddRange(buffer.AsSpan(0, n).ToArray());
                        }
                        catch (Exception) { }
                    }
                }
            });
        }
        public string Received { get { lock (_received) return System.Text.Encoding.Latin1.GetString(_received.ToArray()); } }
        public Uri GetProxy(Uri destination) => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        public bool IsBypassed(Uri host) => false;
        public ICredentials? Credentials { get; set; }
        public void Dispose() => _listener.Stop();
    }

    private static MqttConfig Config(int port, string? user = User, string? password = Password) => new()
    {
        Enabled = true, Host = "127.0.0.1", Port = port, Transport = "websocket", WebSocketPath = "/mqtt", Tls = false,
        Username = user, Password = password, ClientId = "phonebox-ws-proxy",
    };

    [Fact]
    public async Task APlainWebSocketLoginNeverReachesTheSystemProxy()
    {
        using var broker = await MqttTestBroker.StartAsync(user: User, password: Password);
        var (app, port) = await MqttWebSocketTests.BridgeAsync(broker.Port, null);
        await using var _ = app;
        using var proxy = new FakeProxy();
        var saved = HttpClient.DefaultProxy;
        // a ClientWebSocket with default options shares one HTTP handler, which took the default proxy when an earlier
        // test made it: it is dropped here, so the next one is made with the fake proxy, and put back afterwards
        var cached = SharedWebSocketHandlers();
        foreach (var (field, _) in cached) field.SetValue(null, null);
        HttpClient.DefaultProxy = proxy;
        try
        {
            // without a login the system proxy is still used: this shows the fake one is really in the way
            var anonymous = await MqttConnection.TestAsync(MqttConfig.ForTest(Config(port, null, null), new MqttConfig()), CancellationToken.None);
            Assert.False(anonymous.Ok);
            var seen = proxy.Connections;
            Assert.True(seen > 0, "the fake proxy was not used, so this test would prove nothing");

            // with a login it goes straight to the broker on this computer
            var result = await MqttConnection.TestAsync(MqttConfig.ForTest(Config(port), new MqttConfig()), CancellationToken.None);
            Assert.Equal(new MqttTestResult(true, null), result);
            Assert.Contains((User, Password), broker.Logins);
            Assert.Equal(seen, proxy.Connections); // nothing more reached the proxy
            Assert.DoesNotContain(User, proxy.Received);
            Assert.DoesNotContain(Password, proxy.Received);
        }
        finally
        {
            HttpClient.DefaultProxy = saved;
            foreach (var (field, value) in cached) field.SetValue(null, value);
        }
    }

    /// <summary>The static HTTP handlers System.Net.WebSockets keeps for ClientWebSockets with default options.</summary>
    private static List<(System.Reflection.FieldInfo Field, object? Value)> SharedWebSocketHandlers() =>
        typeof(System.Net.WebSockets.ClientWebSocket).Assembly.GetTypes()
            .SelectMany(t => t.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
            .Where(f => !f.IsInitOnly && !f.IsLiteral && typeof(HttpMessageInvoker).IsAssignableFrom(f.FieldType))
            .Select(f => (f, f.GetValue(null)))
            .ToList();
}
