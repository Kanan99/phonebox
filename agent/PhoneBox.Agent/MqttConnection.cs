using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace PhoneBox.Agent;

/// <summary>
/// What the status endpoint says, and nothing more: the state, when a message last arrived (unix ms) and, when something
/// is wrong, the kind of error. Never the broker's address, the user name or a topic.
/// </summary>
public sealed record MqttStatus(string State, long? LastMessageAt, string? ErrorKind);

/// <summary>The answer to Settings › MQTT › Test connection: the same fixed kinds as the status, never the error's text.</summary>
public sealed record MqttTestResult(bool Ok, string? ErrorKind);

/// <summary>A failed connection. Only the kind is kept: the text of a socket or TLS error names the broker.</summary>
internal sealed class MqttFailure(string kind) : Exception(kind)
{
    public string Kind { get; } = kind;
}

/// <summary>
/// What the plain-login check (<see cref="MqttConnection"/>) asks the system: what a name resolves to, and the prefixes
/// of this computer's interfaces. Tests answer both themselves.
/// </summary>
internal sealed class MqttNetwork
{
    public static readonly MqttNetwork System = new();
    public Func<string, CancellationToken, Task<IPAddress[]>> Lookup { get; init; } = Dns.GetHostAddressesAsync;
    public Func<IReadOnlyList<MqttConnection.OnLinkPrefix>> OnLinkPrefixes { get; init; } = MqttConnection.SystemOnLinkPrefixes;
}

/// <summary>
/// Whether to trust the broker's certificate. By default the system's own check (chain and name). A broker with its own
/// certificate is trusted through a CA file (the chain must end in it and the name must still match) or through the
/// SHA-256 fingerprint of its certificate. There is deliberately no way to accept any certificate.
/// </summary>
internal sealed class MqttTrust
{
    private const long MaxCaFileBytes = 1024 * 1024;
    private readonly byte[]? _pin;
    private readonly X509Certificate2Collection? _roots;

    /// <summary>Set when a certificate was refused, so the failure is reported as "tls" whatever the exception says.</summary>
    public volatile bool Rejected;

    public MqttTrust(MqttConfig cfg)
    {
        if (!cfg.Tls) return;
        if (MqttConfig.CleanFingerprint(cfg.PinnedFingerprint) is { } pin) { _pin = Convert.FromHexString(pin); return; }
        if (cfg.CaFile is not { Length: > 0 } file) return;
        try
        {
            if (new FileInfo(file).Length > MaxCaFileBytes) throw new MqttFailure("config");
            var roots = new X509Certificate2Collection();
            try { roots.ImportFromPemFile(file); }
            catch (CryptographicException) { roots.Clear(); }
            if (roots.Count == 0) roots.Add(X509CertificateLoader.LoadCertificateFromFile(file));
            _roots = roots;
        }
        catch (MqttFailure) { throw; }
        catch (Exception) { throw new MqttFailure("config"); }
    }

    public bool Validate(MqttClientCertificateValidationEventArgs args)
    {
        var ok = Check(args.Certificate, args.Chain, args.SslPolicyErrors);
        if (!ok) Rejected = true;
        return ok;
    }

    internal bool Check(X509Certificate? certificate, X509Chain? presented, SslPolicyErrors errors)
    {
        if (certificate is null) return false;
        if (_pin is not null) return CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.GetRawCertData()), _pin);
        if (_roots is null) return errors == SslPolicyErrors.None;
        // the chain may fail only because the system does not know this CA; a wrong name or a missing certificate may not
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(_roots);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        // the certificate must be one for a server (a client certificate from the same CA is not)
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        if (presented is not null)
            foreach (var element in presented.ChainElements.Skip(1)) chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return chain.Build(leaf);
    }
}

/// <summary>
/// The connection to the MQTT broker (Settings › General › MQTT). The agent holds it while it is enabled and keeps
/// trying again, with a longer wait after each failure. It subscribes to the topics in the settings and turns their messages
/// into pushed values (<see cref="MqttFeed"/>), and it publishes only the actions defined in the settings, when an MQTT
/// widget allowed to control them asks (<see cref="MqttActions"/>), and, when Sentry's MQTT switches are on, Sentry's
/// topics (<see cref="SentryMqtt"/>, which also takes its commands from here).
/// </summary>
/// <param name="push">Where the messages of the subscriptions go. Null (only in tests without subscriptions): none is subscribed.</param>
/// <param name="sentry">Where Sentry's commands go. Null: its command topic's messages are ignored.</param>
public sealed class MqttConnection(ConfigStore config, ILogger<MqttConnection> log, PushStore? push = null, SentryService? sentry = null) : BackgroundService
{
    public const string Off = "off", Connecting = "connecting", Connected = "connected", Error = "error";
    /// <summary>The error kind for a login that would cross the internet in clear text (see <see cref="RequirePrivateNetworkAsync"/>).</summary>
    public const string CredentialsNeedTls = "credentials-need-tls";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly SemaphoreSlim TestGate = new(1, 1);

    private volatile MqttStatus _status = new(Off, null, null);
    // the connected client and the settings it was made with: an action is published only on a connection made with the
    // settings saved now, never on one that is still closing after a change (to another broker, say)
    private sealed record Live(IMqttClient Client, string Signature);
    private volatile Live? _live;
    private long _lastMessage;
    // the topics each broker session was subscribed to: with Clean session off the broker keeps them, so a topic that is
    // gone from the settings is unsubscribed on the next connection to that session - also after a visit to another
    // broker - and no session (broker, account, client id) ever hears another's topics
    private readonly Dictionary<string, List<string>> _filtersBySession = [];
    private List<string> _filters = [];
    private readonly TimeSpan _firstWait = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _stableAfter = TimeSpan.FromSeconds(60);

    /// <summary>For tests: shorter waits (internal, so the container does not pick it).</summary>
    internal MqttConnection(ConfigStore config, ILogger<MqttConnection> log, TimeSpan firstWait, TimeSpan stableAfter, PushStore? push = null,
        SentryService? sentry = null) : this(config, log, push, sentry)
    {
        _firstWait = firstWait;
        _stableAfter = stableAfter;
    }

    /// <summary>Counts the connections made, so a publisher notices a new one (and sends its retained messages again).</summary>
    internal long Generation => Interlocked.Read(ref _generation);
    private long _generation;

    /// <summary>True while a connection made with the settings saved now is up.</summary>
    internal bool IsLive => _live is { } live && live.Client.IsConnected && live.Signature == Signature(config.Get());

    public MqttStatus Status
    {
        get
        {
            var at = Interlocked.Read(ref _lastMessage);
            return _status with { LastMessageAt = at > 0 ? at : null };
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var first = _firstWait;
        var wait = first;
        string? lastKind = null;
        string? previous = null; // the settings of the previous attempt
        while (!ct.IsCancellationRequested)
        {
            var all = config.Get();
            var cfg = all.Mqtt;
            if (!cfg.Configured) { _status = new(Off, null, null); wait = first; lastKind = null; previous = null; await Pause(TimeSpan.FromSeconds(2), null, ct); continue; }
            var signature = Signature(all);
            // new settings start over, however they were noticed (a change in the last half second of a pause is not): the
            // wait is the short one again and their first failure is logged even if the old settings failed the same way
            if (signature != previous) { wait = first; lastKind = null; previous = signature; }
            try
            {
                // returns when the settings changed or the agent stops: connect again at once, with what is saved now.
                // The wait and the last error kind reset only once a connection has held for a while: a broker that accepts
                // the login and then drops it (a duplicate client id, an access list) must keep backing off, and must not
                // fill the log with a "connected" and a "failed" line every few seconds.
                await RunAsync(cfg, SentryMqtt.CommandFilter(all), signature, ct,
                    () => { if (lastKind is null) log.LogInformation("mqtt: connected"); },
                    () => { if (lastKind is not null) log.LogInformation("mqtt: connected"); wait = first; lastKind = null; });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                var kind = ex is MqttFailure f ? f.Kind : "other";
                _status = new(Error, null, kind);
                // only the kind is logged, once per change: the text of the error would name the broker
                if (kind != lastKind) log.LogInformation("mqtt: connection failed ({Kind})", kind);
                lastKind = kind;
                // a corrected setting ends the wait: no need to sit out a minute for it
                wait = await Pause(wait, signature, ct) ? first : TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 60));
            }
        }
        _status = new(Off, null, null);
    }

    /// <summary>Waits, or until the settings differ from <paramref name="signature"/>; true when they did.</summary>
    private async Task<bool> Pause(TimeSpan time, string? signature, CancellationToken ct)
    {
        try
        {
            for (var left = time; left > TimeSpan.Zero; left -= TimeSpan.FromMilliseconds(500))
            {
                if (signature is not null && Signature(config.Get()) != signature) return true;
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
        }
        catch (OperationCanceledException) { }
        return false;
    }

    /// <summary>Connects and stays connected until the connection drops (an exception) or the settings change (a return).</summary>
    /// <param name="commandFilter">Sentry's command topic (<see cref="SentryMqtt.CommandFilter"/>), or null when it is off.</param>
    private async Task RunAsync(MqttConfig cfg, string? commandFilter, string signature, CancellationToken ct, Action connected, Action held)
    {
        Interlocked.Exchange(ref _lastMessage, 0);
        _status = new(Connecting, null, null);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // no push store or no subscription: the connection receives nothing, as in the first version
        var subscriptions = push is null ? [] : cfg.Subscriptions;
        var feed = push is null ? null : new MqttFeed(subscriptions, push, log);
        using var client = await OpenAsync(cfg, "", ct, c =>
        {
            c.DisconnectedAsync += _ => { lost.TrySetResult(); return Task.CompletedTask; };
            c.ApplicationMessageReceivedAsync += e =>
            {
                Interlocked.Exchange(ref _lastMessage, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                feed?.Receive(e.ApplicationMessage.Topic, e.ApplicationMessage.Payload);
                // a Sentry command: a retained one is ignored, so a stale "disarm" left on the broker does not act again on
                // every reconnect; only a message published while the agent listens counts
                if (commandFilter is not null && sentry is not null && !e.ApplicationMessage.Retain
                    && SentryMqtt.CommandDevice(config.Get().Sentry.Mqtt.TopicPrefix, e.ApplicationMessage.Topic) is { } device)
                    sentry.MqttCommand(device, e.ApplicationMessage.Payload);
                return Task.CompletedTask;
            };
        });
        var since = System.Diagnostics.Stopwatch.StartNew();
        var holding = false;
        var dropped = false;
        try
        {
            // inside the try: a subscription that fails still ends with the goodbye below, so the broker does not take the
            // connection for a lost one and publish the last will
            var wanted = subscriptions.Select(s => s.Topic!).Append(commandFilter).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            var session = SessionOf(cfg);
            _filters = _filtersBySession.GetValueOrDefault(session) ?? []; // only this session's own topics
            var leftover = cfg.CleanSession ? [] : await UnsubscribeAsync(client, wanted, ct);
            // recorded before the SUBSCRIBE: one that times out may still have reached the broker, so it is unsubscribed
            // later if the setting goes away
            _filters = [.. wanted, .. leftover];
            _filtersBySession[session] = _filters;
            if (wanted.Count > 0) await SubscribeAsync(client, wanted, commandFilter, ct);
            // live before the state says connected: an action sent the moment it does finds the client
            _live = new(client, signature);
            Interlocked.Increment(ref _generation);
            _status = new(Connected, null, null);
            connected();
            while (!ct.IsCancellationRequested && !lost.Task.IsCompleted && Signature(config.Get()) == signature)
            {
                // held for a while: the next drop, after days, is retried in seconds
                if (!holding && since.Elapsed >= _stableAfter) { holding = true; held(); }
                await Task.WhenAny(lost.Task, Task.Delay(1000, ct));
                // settings changed during the wait: a row may be gone, so its waiting value is not written
                if (ct.IsCancellationRequested || Signature(config.Get()) != signature) break;
                feed?.Flush(); // the newest value of a key that had to wait for its second
            }
            // read before our own goodbye below: MQTTnet reports that one as a disconnect too
            // a drop that coincides with a settings change or the agent stopping is not one: the old rows' waiting values
            // are not written then
            dropped = lost.Task.IsCompleted && !ct.IsCancellationRequested && Signature(config.Get()) == signature;
        }
        catch (OperationCanceledException) { }
        finally
        {
            _live = null; // nothing is published on a connection that is ending
            // the values that still waited for their second are written when the connection was dropped (after a settings
            // change they may no longer be wanted); then the feed is closed, so nothing is written while the goodbye is sent
            if (dropped) feed?.Flush(all: true);
            feed?.Stop();
            if (client.IsConnected)
            {
                using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await client.DisconnectAsync(new MqttClientDisconnectOptions(), closing.Token); } catch { /* the broker did not answer the goodbye in time */ }
            }
        }
        // dropped by the broker or the network, not by a settings change or the agent stopping
        if (dropped && !ct.IsCancellationRequested) throw new MqttFailure("other");
    }

    /// <summary>
    /// With Clean session off the broker still has the topics of the previous settings: those that are not wanted any more
    /// are unsubscribed (best effort: the ones that could not be are returned, and tried again on the next connection). After a restart the agent
    /// does not know them, so a broker may keep one until the session ends; its messages are ignored.
    /// </summary>
    private async Task<List<string>> UnsubscribeAsync(IMqttClient client, List<string> wanted, CancellationToken ct)
    {
        var stale = _filters.Where(f => !wanted.Contains(f, StringComparer.Ordinal)).ToList();
        if (stale.Count == 0) return [];
        var options = new MqttClientUnsubscribeOptionsBuilder();
        foreach (var topic in stale) options.WithTopicFilter(topic);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        try { await client.UnsubscribeAsync(options.Build(), timeout.Token); return []; }
        catch (Exception) when (!ct.IsCancellationRequested) { return stale; } // the ones left over are tried again next time
    }

    /// <summary>
    /// Subscribes to the topics at once: QoS 0 for values, QoS 1 for Sentry's command topic (a command should arrive,
    /// a value is replaced by the next one anyway). A refusal is logged without the topic.
    /// </summary>
    private async Task SubscribeAsync(IMqttClient client, List<string> topics, string? commandFilter, CancellationToken ct)
    {
        var options = new MqttClientSubscribeOptionsBuilder();
        foreach (var topic in topics)
            options.WithTopicFilter(f => f.WithTopic(topic).WithQualityOfServiceLevel(topic == commandFilter
                ? MqttQualityOfServiceLevel.AtLeastOnce : MqttQualityOfServiceLevel.AtMostOnce));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        MqttClientSubscribeResult result;
        try { result = await client.SubscribeAsync(options.Build(), timeout.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or MqttCommunicationTimedOutException && !ct.IsCancellationRequested) { throw new MqttFailure("timeout"); }
        // the broker answers per topic; 0x80 and above is a refusal (an access list, say)
        var refused = result.Items.Count(i => (int)i.ResultCode >= 0x80);
        if (refused > 0) log.LogInformation("mqtt: the broker refused {Count} of {Total} subscriptions", refused, result.Items.Count);
    }

    // the settings the connection was made with, to notice a change; compared in memory and never logged
    // (the actions are left out: a changed button needs no new connection, and the subscriptions stay as they are).
    // Sentry's command topic is part of it: turning the commands on or off, or a new prefix, subscribes again.
    private static string Signature(AgentConfig all)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(all.Mqtt)!.AsObject();
        node.Remove(nameof(MqttConfig.Actions));
        node["SentryCommands"] = SentryMqtt.CommandFilter(all);
        return node.ToJsonString();
    }

    /// <summary>
    /// Publishes an action's message on the live connection (<see cref="MqttActions.RunAsync"/> decides whether it may).
    /// The topic and the payload are never logged; the result says only whether the broker took it.
    /// </summary>
    public Task<MqttPublishResult> PublishAsync(MqttAction action, string payload, CancellationToken ct) =>
        PublishAsync(action.Topic!, Encoding.UTF8.GetBytes(payload), action.Qos, action.Retain, ct);

    /// <summary>
    /// Publishes a message on the live connection: an action's (above) or Sentry's (<see cref="SentryMqtt"/>, which
    /// checks its topics). Nothing is sent on a connection made with other settings than the saved ones.
    /// </summary>
    internal async Task<MqttPublishResult> PublishAsync(string topic, byte[] payload, int qos, bool retain, CancellationToken ct)
    {
        var live = _live;
        if (live is null || !live.Client.IsConnected || live.Signature != Signature(config.Get())) return MqttPublishResult.NotConnected;
        var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload)
            .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)Math.Clamp(qos, 0, 2)).WithRetainFlag(retain).Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            var result = await live.Client.PublishAsync(message, timeout.Token);
            return result.IsSuccess ? MqttPublishResult.Sent : MqttPublishResult.Refused;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // the connection closed meanwhile (a settings change, a drop): it was not sent
        catch (Exception ex) when (ex is ObjectDisposedException or MqttClientNotConnectedException) { return MqttPublishResult.NotConnected; }
        // no answer in time (QoS 1 or 2) or the connection broke mid-way: it may not have arrived
        catch (Exception) { return MqttPublishResult.Refused; }
    }

    /// <summary>What names a broker session: the broker, the way to it, the account and the client id.</summary>
    private static string SessionOf(MqttConfig c)
        => System.Text.Json.JsonSerializer.Serialize(new { c.Host, c.Port, c.Transport, c.WebSocketPath, c.Tls, c.Username, ClientId = ClientIdOf(c) });

    /// <summary>The client id the connection uses: the one set, or one made from this computer's name.</summary>
    private static string ClientIdOf(MqttConfig cfg) => cfg.ClientId ?? "phonebox-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName)))[..8].ToLowerInvariant();

    /// <summary>Settings › Test connection: connects once with these settings, then disconnects. Its client id differs from the real connection's, so the broker does not drop that one.</summary>
    public static Task<MqttTestResult> TestAsync(MqttConfig cfg, CancellationToken ct) => TestAsync(cfg, ct, null);

    /// <param name="network">For tests: name lookups and this computer's networks (default: the system's).</param>
    internal static async Task<MqttTestResult> TestAsync(MqttConfig cfg, CancellationToken ct, MqttNetwork? network)
    {
        if (cfg.Host is null) return new(false, "config");
        await TestGate.WaitAsync(ct);
        try
        {
            using var client = await OpenAsync(cfg, "-test", ct, network: network);
            if (client.IsConnected)
            {
                using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await client.DisconnectAsync(new MqttClientDisconnectOptions(), closing.Token); } catch { /* connected is the answer */ }
            }
            return new(true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (MqttFailure f) { return new(false, f.Kind); }
        finally { TestGate.Release(); }
    }

    /// <summary>A connected client. Throws <see cref="MqttFailure"/> (a kind only) when the connection cannot be made.</summary>
    internal static async Task<IMqttClient> OpenAsync(MqttConfig cfg, string idSuffix, CancellationToken ct, Action<IMqttClient>? attach = null, MqttNetwork? network = null)
    {
        // the saved text may be anything (a pasted mqtt:// address): only a plain host name or IP address is connected to
        if (MqttConfig.CleanHost(cfg.Host) is not { } host) throw new MqttFailure("config");
        // before the client exists: a refused login must not leave this computer in any form, not even as a CONNECT
        // packet (the password is in it)
        if (PlainLogin(cfg)) await RequirePrivateNetworkAsync(host, network ?? MqttNetwork.System, ct);
        var trust = new MqttTrust(cfg);
        var client = new MqttClientFactory().CreateMqttClient();
        try
        {
            attach?.Invoke(client);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            var result = await client.ConnectAsync(Options(cfg, idSuffix, trust), timeout.Token);
            // a broker that refuses the login answers with a code instead of failing the call
            if (result.ResultCode != MqttClientConnectResultCode.Success) throw new MqttFailure(KindOf(result.ResultCode));
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new MqttFailure(KindOf(ex, trust.Rejected));
        }
    }

    /// <summary>A user name (and with it the password) that would travel without TLS: plain TCP or ws://.</summary>
    private static bool PlainLogin(MqttConfig cfg) => !cfg.Tls && cfg.Username is not null;

    /// <summary>
    /// A user name and password without TLS (plain TCP or ws://) go only to a broker on a private network: every address
    /// the name resolves to must be in a private range (<see cref="IsPrivateNetwork"/>) or on this computer's own local
    /// network (<see cref="IsOnLink"/>). Anything else is refused with <see cref="CredentialsNeedTls"/>, so a broker on
    /// the internet never gets the login in clear text.
    /// </summary>
    /// <remarks>
    /// MQTTnet looks the name up again when it connects, and the address is deliberately not pinned: a name with
    /// several addresses keeps the system's fallback from one to the next (localhost as ::1, then 127.0.0.1). A name
    /// server that answers differently the second time could still steer the login elsewhere; this check guards a
    /// broker the user chose, not against a hostile name server, which only TLS does.
    /// </remarks>
    private static async Task RequirePrivateNetworkAsync(string host, MqttNetwork network, CancellationToken ct)
    {
        IPAddress[] addresses;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(ConnectTimeout);
            try { addresses = IPAddress.TryParse(host, out var ip) ? [ip] : await network.Lookup(host, timeout.Token); }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (Exception ex) { throw new MqttFailure(KindOf(ex, false)); }
        }
        // no address at all is not "every address is private"
        if (addresses.Length == 0) throw new MqttFailure("dns");
        if (addresses.All(IsPrivateNetwork)) return;
        // only now: reading the interfaces costs more than a range check, and most brokers pass that
        var onLink = network.OnLinkPrefixes();
        if (!addresses.All(a => IsPrivateNetwork(a) || IsOnLink(a, onLink))) throw new MqttFailure(CredentialsNeedTls);
    }

    /// <summary>
    /// Whether the address lies in a prefix attached to one of this computer's interfaces: the home network, also where
    /// it hands out global IPv6 addresses (a .local name of a dual-stack broker resolves to one). Such traffic does not
    /// pass a router, so it does not cross the internet.
    /// </summary>
    internal static bool IsOnLink(IPAddress ip, IReadOnlyList<OnLinkPrefix> prefixes)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var bytes = ip.GetAddressBytes();
        foreach (var prefix in prefixes)
        {
            var network = prefix.Address.IsIPv4MappedToIPv6 ? prefix.Address.MapToIPv4() : prefix.Address;
            if (network.AddressFamily != ip.AddressFamily || !Plausible(network.AddressFamily, prefix.Length)) continue;
            var net = network.GetAddressBytes();
            int full = prefix.Length / 8, rest = prefix.Length % 8;
            if (!bytes.AsSpan(0, full).SequenceEqual(net.AsSpan(0, full))) continue;
            if (rest == 0 || ((bytes[full] ^ net[full]) & (0xFF << (8 - rest)) & 0xFF) == 0) return true;
        }
        return false;
    }

    /// <summary>
    /// A prefix length that describes a local network. A missing or nonsense one (0, which would make every address
    /// "local", or anything shorter than a large site) is ignored rather than trusted; a full-length one (/32, /128)
    /// matches only the computer's own address, which is fine.
    /// </summary>
    private static bool Plausible(AddressFamily family, int length) => family switch
    {
        AddressFamily.InterNetwork => length is >= 16 and <= 32,
        AddressFamily.InterNetworkV6 => length is >= 48 and <= 128,
        _ => false,
    };

    /// <summary>The address and prefix length of one of this computer's interface addresses.</summary>
    internal readonly record struct OnLinkPrefix(IPAddress Address, int Length);

    /// <summary>The prefixes of the interfaces that are up, loopback aside (it is allowed by its range anyway).</summary>
    internal static IReadOnlyList<OnLinkPrefix> SystemOnLinkPrefixes()
    {
        var result = new List<OnLinkPrefix>();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up
                    || ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    // a platform that cannot tell the prefix gives no on-link network: the range check alone decides
                    try { result.Add(new(ua.Address, ua.PrefixLength)); }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { } // no interface list: the same
        return result;
    }

    /// <summary>
    /// Whether a login may travel to this address without TLS: this computer (127.0.0.0/8, ::1), a private network
    /// (10/8, 172.16/12, 192.168/16, fc00::/7), a link-local address (169.254/16, fe80::/10) or Tailscale's range
    /// (100.64.0.0/10), whose traffic WireGuard already encrypts. Beyond these ranges only the computer's own networks
    /// (<see cref="IsOnLink"/>) are local; everything else counts as the internet.
    /// </summary>
    internal static bool IsPrivateNetwork(IPAddress ip)
    {
        // ::ffff:10.0.0.1 is 10.0.0.1 on the wire
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        return ip.AddressFamily switch
        {
            AddressFamily.InterNetwork => b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && (b[1] & 0xC0) == 64),
            AddressFamily.InterNetworkV6 => (b[0] & 0xFE) == 0xFC || ip.IsIPv6LinkLocal,
            _ => false,
        };
    }

    internal static MqttClientOptions Options(MqttConfig cfg, string idSuffix, MqttTrust trust)
    {
        var id = ClientIdOf(cfg);
        var b = new MqttClientOptionsBuilder()
            .WithProtocolVersion(MqttProtocolVersion.V311) // what every broker speaks; MQTT 5 can come later
            .WithClientId(id + idSuffix)
            .WithCleanSession(cfg.CleanSession)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(cfg.KeepAliveSec))
            .WithTimeout(ConnectTimeout);
        // a password goes only with a user name
        if (cfg.Username is { } user) b.WithCredentials(user, cfg.Password ?? "");
        if (cfg.WillTopic is { } topic)
            b.WithWillTopic(topic).WithWillPayload(cfg.WillPayload ?? "").WithWillRetain(cfg.WillRetain)
                .WithWillQualityOfServiceLevel((MqttQualityOfServiceLevel)cfg.WillQos);
        var host = MqttConfig.CleanHost(cfg.Host)!;
        if (cfg.Transport == MqttConfig.WebSocket)
        {
            var name = host.Contains(':') ? $"[{host}]" : host;
            b.WithWebSocketServer(w =>
            {
                w.WithUri($"{(cfg.Tls ? "wss" : "ws")}://{name}:{cfg.Port}{cfg.WebSocketPath}");
                // a login in clear text goes straight to the broker the check above let through: through the system's
                // HTTP proxy it would reach the proxy first, readable there. Proxy options without an address mean no
                // proxy at all, not the system's. wss:// may keep the proxy: it only relays a tunnel that TLS seals
                // end to end, and the certificate check still applies.
                if (PlainLogin(cfg)) w.WithProxyOptions(new MqttClientWebSocketProxyOptions());
            });
        }
        else b.WithTcpServer(host, cfg.Port);
        if (cfg.Tls) b.WithTlsOptions(t => t.UseTls().WithCertificateValidationHandler(trust.Validate));
        var options = b.Build();
        // fails closed: without those options (the system's proxy) or with a proxy address, a proxy would read the
        // login, so nothing is sent
        if (PlainLogin(cfg) && options.ChannelOptions is MqttClientWebSocketOptions ws && ws.ProxyOptions is not { Address: null or "" })
            throw new MqttFailure(CredentialsNeedTls);
        return options;
    }

    /// <summary>The kind for a connection the broker refused.</summary>
    internal static string KindOf(MqttClientConnectResultCode code) => code switch
    {
        MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.NotAuthorized or MqttClientConnectResultCode.Banned
            or MqttClientConnectResultCode.BadAuthenticationMethod => "auth",
        MqttClientConnectResultCode.ServerUnavailable or MqttClientConnectResultCode.ServerBusy or MqttClientConnectResultCode.UnspecifiedError => "other",
        _ => "protocol",
    };

    /// <summary>The kind of an error, from a fixed list. Only the type of each exception is looked at, never its text.</summary>
    internal static string KindOf(Exception ex, bool certificateRefused)
    {
        if (certificateRefused) return "tls";
        // a WebSocket error wraps the socket error that explains it, so the specific kinds are looked for first
        for (var e = ex; e is not null; e = e.InnerException)
            switch (e)
            {
                case MqttFailure f: return f.Kind;
                case AuthenticationException: return "tls";
                case SocketException s:
                    return s.SocketErrorCode switch
                    {
                        SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData => "dns",
                        SocketError.ConnectionRefused => "refused",
                        SocketError.TimedOut => "timeout",
                        _ => "other",
                    };
                case MqttCommunicationTimedOutException or TimeoutException or OperationCanceledException: return "timeout";
            }
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is MqttProtocolViolationException or System.Net.WebSockets.WebSocketException) return "protocol";
        return "other";
    }
}
