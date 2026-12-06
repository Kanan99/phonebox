using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Each phone's own Wi-Fi key (S6): how keys are handed out, found, kept and revoked.</summary>
public sealed class PhoneKeysTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-phone-keys-" + Guid.NewGuid());
    private long _now = 1_800_000_000_000;

    public PhoneKeysTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private PhoneKeys Keys() => new(_dir, () => _now);

    private static LanConfig Lan(bool acceptShared = true) =>
        new() { Enabled = true, Token = "shared-key-0123456789abcdef0123456789ab", WebhookToken = "hook-key-0123456789abcdef0123456789abcd", AcceptSharedKey = acceptShared };

    private static HeaderDictionary Headers(params (string Name, string Value)[] headers)
    {
        var h = new HeaderDictionary();
        foreach (var (name, value) in headers) h[name] = value;
        return h;
    }

    [Fact]
    public void AKeyFindsItsOwnPhoneOnlyAndAnotherPhonesKeyFindsThatPhone()
    {
        var keys = Keys();
        var a = keys.Issue("phoneA", "Pixel 8", "usb", PhoneKeys.Replace.None)!.Value;
        var b = keys.Issue("phoneB", "Pixel 9", "usb", PhoneKeys.Replace.None)!.Value;
        Assert.Equal(a.Phone.Id, keys.Find("Bearer " + a.Key)?.Id);
        Assert.Equal(b.Phone.Id, keys.Find("Bearer " + b.Key)?.Id);
        Assert.Null(keys.Find(a.Key)); // without "Bearer "
        Assert.Null(keys.Find("Bearer " + a.Key + "x"));
        Assert.Null(keys.Find("Bearer "));
        Assert.Null(keys.FindKey(new string('a', 300)));
        Assert.Matches("^[0-9a-f]{16}$", a.Phone.Id);
        Assert.Equal(PhoneKeys.HashOf(a.Key), a.Phone.Hash);
    }

    [Fact]
    public void TheRequestCheckTellsAPhoneKeyFromTheSharedKey()
    {
        var keys = Keys();
        var lan = Lan();
        var a = keys.Issue("phoneA", null, "usb", PhoneKeys.Replace.None)!.Value;
        Assert.Equal(PhoneBox.Agent.Lan.LanAccess.Phone,
            PhoneBox.Agent.Lan.AuthorizeRequest(lan, keys, "GET", "/api/state", "", "Bearer " + a.Key, null, out var phone));
        Assert.Equal("phoneA", phone?.Device);
        Assert.Equal(PhoneBox.Agent.Lan.LanAccess.Phone,
            PhoneBox.Agent.Lan.AuthorizeRequest(lan, keys, "GET", "/api/state", "", "Bearer " + lan.Token, null, out phone));
        Assert.Null(phone);
        // a phone's key is never a webhook key in ?token=, and a revoked one is nothing at all
        Assert.Equal(PhoneBox.Agent.Lan.LanAccess.Denied,
            PhoneBox.Agent.Lan.AuthorizeRequest(lan, keys, "POST", "/api/push/x", "", null, a.Key, out _));
        Assert.Equal(PhoneKeys.Revoked.Done, keys.Revoke(a.Phone.Id));
        Assert.Equal(PhoneBox.Agent.Lan.LanAccess.Denied,
            PhoneBox.Agent.Lan.AuthorizeRequest(lan, keys, "GET", "/api/state", "", "Bearer " + a.Key, null, out _));
        // the shared key, turned off
        Assert.Equal(PhoneBox.Agent.Lan.LanAccess.Denied,
            PhoneBox.Agent.Lan.AuthorizeRequest(Lan(acceptShared: false), keys, "GET", "/api/state", "", "Bearer " + lan.Token, null, out _));
        // settings and pairing stay off the Wi-Fi port whatever the key
        var b = keys.Issue("phoneB", null, "usb", PhoneKeys.Replace.None)!.Value;
        Assert.Equal(PhoneBox.Agent.Lan.LanAccess.Denied,
            PhoneBox.Agent.Lan.AuthorizeRequest(lan, keys, "DELETE", "/api/lan/phones/" + b.Phone.Id, "", "Bearer " + b.Key, null, out _));
        Assert.Equal(PhoneBox.Agent.Lan.LanAccess.Denied,
            PhoneBox.Agent.Lan.AuthorizeRequest(lan, keys, "GET", "/api/pair", "", "Bearer " + b.Key, null, out _));
    }

    [Fact]
    public void AnOlderAppOverUsbGetsTheSharedKeyWhileItIsAccepted()
    {
        var keys = Keys();
        // it would store whatever comes, once a minute: a new key each time would churn, so it keeps the shared one
        Assert.Equal((Lan().Token, "shared", null), keys.ForUsbPairing(Lan(), Headers(("X-PhoneBox-Device", "old1"))));
        // an app that says it keeps a key but names no valid device is treated the same: a key is bound to a device id
        Assert.Equal((Lan().Token, "shared", null), keys.ForUsbPairing(Lan(), Headers((PhoneKeys.PairingHeader, "2"))));
        Assert.Equal((Lan().Token, "shared", null), keys.ForUsbPairing(Lan(), Headers((PhoneKeys.PairingHeader, "2"), ("X-PhoneBox-Device", "a/b"))));
        var (token, kind, error) = keys.ForUsbPairing(Lan(acceptShared: false), Headers(("X-PhoneBox-Device", "old1")));
        Assert.Null(token);
        Assert.Null(kind);
        Assert.Contains("Update the PhoneBox app", error);
        Assert.Empty(keys.All());
    }

    [Fact]
    public void ACurrentAppOverUsbGetsAKeyOfItsOwnAndKeepsIt()
    {
        var keys = Keys();
        var first = keys.ForUsbPairing(Lan(), Headers((PhoneKeys.PairingHeader, "2"), ("X-PhoneBox-Device", "phone1"), ("X-PhoneBox-Model", "Pixel 8")));
        Assert.Equal("phone", first.Kind);
        Assert.NotEqual(Lan().Token, first.Token);
        var record = Assert.Single(keys.All());
        Assert.Equal(("phone1", "Pixel 8", "usb"), (record.Device, record.Model, record.Via));
        // the refresh a minute later sends the key it holds: the same key comes back, nothing new is made
        var again = keys.ForUsbPairing(Lan(), Headers((PhoneKeys.PairingHeader, "2"), ("X-PhoneBox-Device", "phone1"), (PhoneKeys.HeldKeyHeader, first.Token!)));
        Assert.Equal((first.Token, "phone", null), again);
        Assert.Single(keys.All());
        // a phone still on the shared key is moved to its own over USB too, and a phone that lost its key (or had it
        // revoked) gets a new one that replaces whatever that phone had: one key per phone over USB
        var moved = keys.ForUsbPairing(Lan(acceptShared: false), Headers((PhoneKeys.PairingHeader, "2"), ("X-PhoneBox-Device", "phone1"), (PhoneKeys.HeldKeyHeader, Lan().Token!)));
        Assert.Equal("phone", moved.Kind);
        Assert.NotEqual(first.Token, moved.Token);
        Assert.Equal(PhoneKeys.HashOf(moved.Token!), Assert.Single(keys.All()).Hash);
        Assert.Null(keys.FindKey(first.Token));
    }

    [Fact]
    public void AnUnusedKeyIsReplacedForTheSamePhoneAndAUsedOneIsNot()
    {
        var keys = Keys();
        var a = keys.Issue("phone1", null, "code", PhoneKeys.Replace.Unused)!.Value;
        var b = keys.Issue("phone1", null, "code", PhoneKeys.Replace.Unused)!.Value;
        Assert.Null(keys.FindKey(a.Key));
        keys.Seen(keys.FindKey(b.Key)!);
        var c = keys.Issue("phone1", null, "code", PhoneKeys.Replace.Unused)!.Value;
        Assert.NotNull(keys.FindKey(b.Key));
        Assert.NotNull(keys.FindKey(c.Key));
        // an unused key made another way is not one a claim replaces (a QR claim never removes a key traded or made over USB)
        var traded = keys.Upgrade("phone3", null).Issued!.Value;
        keys.Issue("phone3", null, "code", PhoneKeys.Replace.Unused);
        Assert.NotNull(keys.FindKey(traded.Key));
        // another phone's keys are never touched
        var other = keys.Issue("phone2", null, "usb", PhoneKeys.Replace.All)!.Value;
        Assert.NotNull(keys.FindKey(b.Key));
        Assert.NotNull(keys.FindKey(other.Key));
        Assert.Equal(5, keys.All().Count);
    }

    [Fact]
    public void ThereIsALimitToHowManyPhonesArePaired()
    {
        var keys = Keys();
        for (var i = 0; i < PhoneKeys.MaxPhones; i++) Assert.NotNull(keys.Issue("p" + i, null, "code", PhoneKeys.Replace.None));
        Assert.True(keys.Full);
        Assert.Null(keys.Issue("onemore", null, "code", PhoneKeys.Replace.None));
        Assert.Equal((null, null, PhoneKeys.TooMany), keys.ForUsbPairing(Lan(), Headers((PhoneKeys.PairingHeader, "2"), ("X-PhoneBox-Device", "new1"))));
        // the same phone over USB replaces its own key, so it is never locked out by the limit
        Assert.Equal("phone", keys.ForUsbPairing(Lan(), Headers((PhoneKeys.PairingHeader, "2"), ("X-PhoneBox-Device", "p3"))).Kind);
    }

    [Fact]
    public void DeviceIdsAndModelsAreCleaned()
    {
        var keys = Keys();
        Assert.Throws<ArgumentException>(() => keys.Issue("../etc/passwd", null, "code", PhoneKeys.Replace.None));
        Assert.Throws<ArgumentException>(() => keys.Issue("", null, "code", PhoneKeys.Replace.None));
        var weird = keys.Issue("phone1", "Pixel‮ 8\n" + new string('x', 80), "code", PhoneKeys.Replace.None)!.Value;
        Assert.Equal(40, weird.Phone.Model!.Length);
        Assert.DoesNotContain('‮', weird.Phone.Model);
    }

    [Fact]
    public void LastSeenIsWrittenTheFirstTimeAndThenNowAndThen()
    {
        var keys = Keys();
        var a = keys.Issue("phone1", null, "code", PhoneKeys.Replace.None)!.Value;
        keys.Seen(a.Phone);
        Assert.Equal(_now, Keys().FindKey(a.Key)!.LastSeen);
        var firstWrite = _now;
        _now += 60_000;
        keys.Seen(a.Phone);
        Assert.Equal(_now, keys.FindKey(a.Key)!.LastSeen); // in memory at once
        Assert.Equal(firstWrite, Keys().FindKey(a.Key)!.LastSeen); // on disk later
        _now += PhoneKeys.SeenWriteEveryMs;
        keys.Seen(a.Phone);
        Assert.Equal(_now, Keys().FindKey(a.Key)!.LastSeen);
    }

    [Fact]
    public void TheSharedKeysLastUseIsKeptForSettings()
    {
        var keys = Keys();
        Assert.Equal((null, null), keys.SharedKeyLastUsed);
        keys.SharedKeySeen("Pixel 6");
        Assert.Equal((_now, "Pixel 6"), keys.SharedKeyLastUsed);
        Assert.Equal((_now, "Pixel 6"), Keys().SharedKeyLastUsed);
    }

    [Fact]
    public void RevokingEndsWhatThePhoneHasOpenAndOnlyThat()
    {
        var keys = Keys();
        var a = keys.Issue("phoneA", null, "usb", PhoneKeys.Replace.None)!.Value;
        var b = keys.Issue("phoneB", null, "usb", PhoneKeys.Replace.None)!.Value;
        var endA = keys.EndOf(a.Phone);
        var endB = keys.EndOf(b.Phone);
        var shared = keys.SharedKeyEnd;
        Assert.Equal(PhoneKeys.Revoked.Done, keys.Revoke(a.Phone.Id));
        Assert.True(endA.IsCancellationRequested);
        Assert.False(endB.IsCancellationRequested);
        Assert.False(shared.IsCancellationRequested);
        Assert.True(keys.EndOf(a.Phone).IsCancellationRequested); // a request that raced the revoke ends at once
        Assert.Null(Keys().FindKey(a.Key)); // and it stays revoked after a restart
    }

    [Fact]
    public void TheSettingsEndTheSharedKeyAndANewSharedKeyUnpairsEveryone()
    {
        var keys = Keys();
        var a = keys.Issue("phoneA", null, "usb", PhoneKeys.Replace.None)!.Value;
        keys.SettingsSaved(Lan());
        var shared = keys.SharedKeyEnd;
        keys.SettingsSaved(Lan()); // saved without a change: nothing ends
        Assert.False(shared.IsCancellationRequested);
        keys.SettingsSaved(Lan(acceptShared: false));
        Assert.True(shared.IsCancellationRequested);
        Assert.NotNull(keys.FindKey(a.Key));
        Assert.False(keys.SharedKeyEnd.IsCancellationRequested); // a fresh one for when it is turned on again

        var lan = Lan(acceptShared: false);
        lan.Token = "another-shared-key-0123456789abcdef01234";
        var endA = keys.EndOf(keys.FindKey(a.Key)!);
        keys.SettingsSaved(lan);
        Assert.True(endA.IsCancellationRequested);
        Assert.Empty(keys.All());
        Assert.Empty(Keys().All());
    }

    [Fact]
    public void AnUnreadableFileIsSetAsideAndNothingIsTrusted()
    {
        File.WriteAllText(Path.Combine(_dir, PhoneKeys.FileName), "{ not json");
        var keys = Keys();
        Assert.Empty(keys.All());
        Assert.True(File.Exists(Path.Combine(_dir, PhoneKeys.FileName + ".bad")));
        // a record with a malformed hash or id is skipped rather than trusted
        File.WriteAllText(Path.Combine(_dir, PhoneKeys.FileName),
            "{\"phones\":[{\"id\":\"0123456789abcdef\",\"hash\":\"\"},{\"id\":\"x\",\"hash\":\"" + PhoneKeys.HashOf("k") + "\"}]}");
        Assert.Empty(Keys().All());
        Assert.Null(Keys().FindKey(""));
    }

    [Fact]
    public void ARecordWithoutADeviceTakesTheIdOfItsFirstRequestAndKeepsIt()
    {
        // a record without a device id (a file from before, edited by hand): never a made-up id
        var key = PhoneKeys.NewKey();
        File.WriteAllText(Path.Combine(_dir, PhoneKeys.FileName),
            "{\"phones\":[{\"id\":\"0123456789abcdef\",\"hash\":\"" + PhoneKeys.HashOf(key) + "\"}]}");
        var keys = Keys();
        var phone = keys.FindKey(key)!;
        Assert.Null(phone.Device);
        Assert.Null(keys.Seen(phone, null)); // a request naming none leaves it unbound
        Assert.Null(keys.Seen(phone, "not/valid"));
        Assert.Equal("phone7", keys.Seen(phone, "phone7"));
        Assert.Equal("phone7", keys.Seen(phone, "phone8")); // bound for good: a later request cannot move it
        Assert.Equal("phone7", Keys().FindKey(key)!.Device); // and written down
    }

    [Fact]
    public void ATradedKeyIsLimited()
    {
        var keys = Keys();
        Assert.Equal(PhoneKeys.UpgradeRefusal.NoDevice, keys.Upgrade(null, null).Refusal);
        Assert.Equal(PhoneKeys.UpgradeRefusal.NoDevice, keys.Upgrade("../x", null).Refusal);
        // one per device: asked again before it was used, the earlier one goes
        var first = keys.Upgrade("phone1", "Pixel 6").Issued!.Value;
        var second = keys.Upgrade("phone1", "Pixel 6").Issued!.Value;
        Assert.Null(keys.FindKey(first.Key));
        keys.Seen(keys.FindKey(second.Key)!);
        Assert.Equal(PhoneKeys.UpgradeRefusal.InUse, keys.Upgrade("phone1", null).Refusal);
        Assert.NotNull(keys.FindKey(second.Key));
        // a device with a key in use from USB or a QR code gets none either
        var usb = keys.Issue("phone2", null, "usb", PhoneKeys.Replace.None)!.Value;
        keys.Seen(keys.FindKey(usb.Key)!);
        Assert.Equal(PhoneKeys.UpgradeRefusal.InUse, keys.Upgrade("phone2", null).Refusal);
        // a limit of their own, so USB and QR pairing keep their room
        for (var i = 2; i <= PhoneKeys.MaxUpgradeKeys; i++) Assert.Equal(PhoneKeys.UpgradeRefusal.None, keys.Upgrade("t" + i, null).Refusal);
        Assert.Equal(PhoneKeys.UpgradeRefusal.TooMany, keys.Upgrade("t99", null).Refusal);
        Assert.False(keys.Full);
    }

    [Fact]
    public void TurningTheSharedKeyOffRevokesTradedKeysNeverUsed()
    {
        var keys = Keys();
        keys.SettingsSaved(Lan());
        var unused = keys.Upgrade("phone1", null).Issued!.Value;
        var used = keys.Upgrade("phone2", null).Issued!.Value;
        var paired = keys.Issue("phone3", null, "code", PhoneKeys.Replace.None)!.Value; // unused, but not traded
        keys.Seen(keys.FindKey(used.Key)!);
        keys.SettingsSaved(Lan(acceptShared: false));
        Assert.Null(keys.FindKey(unused.Key));
        Assert.NotNull(keys.FindKey(used.Key));
        Assert.NotNull(keys.FindKey(paired.Key));
        Assert.Null(Keys().FindKey(unused.Key));
    }

    [Fact]
    public void ARevokeThatCouldNotBeWrittenIsReportedAndWrittenLater()
    {
        var keys = Keys();
        var a = keys.Issue("phone1", null, "code", PhoneKeys.Replace.None)!.Value;
        var b = keys.Issue("phone2", null, "code", PhoneKeys.Replace.None)!.Value;
        var blocker = Path.Combine(_dir, PhoneKeys.FileName + ".tmp");
        Directory.CreateDirectory(blocker); // the next write cannot create its file
        Assert.Equal(PhoneKeys.Revoked.NotSaved, keys.Revoke(a.Phone.Id));
        Assert.Null(keys.FindKey(a.Key)); // refused at once all the same
        Assert.True(keys.Unsaved);
        Assert.NotNull(Keys().FindKey(a.Key)); // a restart now would bring it back: hence the report
        keys.RevokeAll();
        Assert.True(keys.Unsaved);
        Directory.Delete(blocker);
        // tried again on a later use, not at once on every request
        Assert.True(keys.Unsaved);
        _now += PhoneKeys.SaveRetryMs;
        keys.All();
        Assert.False(keys.Unsaved);
        Assert.Null(Keys().FindKey(a.Key));
        Assert.Null(Keys().FindKey(b.Key));
    }

    // ---- pairing with the QR code ----

    private sealed class Claimed(int status, JsonElement? body, bool codeStillWorks)
    {
        public int Status { get; } = status;
        public JsonElement? Body { get; } = body;
        public bool CodeStillWorks { get; } = codeStillWorks;
    }

    private async Task<Claimed> ClaimAsync(PhoneKeys keys, LanConfig lan, params (string Name, string Value)[] headers)
    {
        var config = Path.Combine(_dir, "config.json");
        File.WriteAllText(config, JsonSerializer.Serialize(new { lan }, ConfigStore.WriteOpts));
        var store = new ConfigStore(config);
        var codes = new PairingCodes();
        var (code, _, _) = codes.Start(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        ctx.Request.Method = "POST";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"code\":\"" + code + "\"}"));
        foreach (var (name, value) in headers) ctx.Request.Headers[name] = value;
        using var cert = PhoneBox.Agent.Lan.Certificate(_dir);
        var result = await Program.ClaimPairingAsync(ctx.Request, store, codes, keys, cert, 8766, NullLogger.Instance);
        var status = (result as IStatusCodeHttpResult)?.StatusCode ?? 200;
        var answer = (result as IValueHttpResult)?.Value;
        return new Claimed(status, answer is null ? null : JsonSerializer.SerializeToElement(answer),
            codes.Claim(code, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task AClaimGivesAnAndroidPhoneAKeyOfItsOwn()
    {
        var keys = Keys();
        var claimed = await ClaimAsync(keys, Lan(), (PhoneKeys.PairingHeader, "2"), ("X-PhoneBox-Device", "phone1"), ("X-PhoneBox-Model", "Pixel 8"));
        Assert.Equal(200, claimed.Status);
        var token = claimed.Body!.Value.GetProperty("token").GetString()!;
        Assert.Equal("phone", claimed.Body.Value.GetProperty("key").GetString());
        Assert.NotEqual(Lan().Token, token);
        var record = keys.FindKey(token)!;
        Assert.Equal(("phone1", "Pixel 8", "code"), (record.Device, record.Model, record.Via));
    }

    [Fact]
    public async Task AnIphoneClaimKeepsTheSharedKeyWhileItIsAccepted()
    {
        var keys = Keys();
        var claimed = await ClaimAsync(keys, Lan(), ("X-PhoneBox-Platform", "ios"), ("X-PhoneBox-Model", "iPhone15,2"));
        Assert.Equal(Lan().Token, claimed.Body!.Value.GetProperty("token").GetString());
        Assert.Equal("shared", claimed.Body.Value.GetProperty("key").GetString());
        Assert.Empty(keys.All());
        // with the shared key off, an iPhone is told to turn it on: a key bound to no device id would lose its pages
        var refused = await ClaimAsync(keys, Lan(acceptShared: false), ("X-PhoneBox-Platform", "ios"));
        Assert.Equal(StatusCodes.Status426UpgradeRequired, refused.Status);
        Assert.Contains("iOS app", refused.Body!.Value.GetProperty("error").GetString());
        Assert.Empty(keys.All());
    }

    // An older Android app sends no device id with its claim: a key of its own would be bound to no id, and the phone
    // would lose its pages, widget rights and name. It gets the shared key while that is accepted.
    [Fact]
    public async Task AnOlderAppsClaimKeepsItsIdentity()
    {
        var keys = Keys();
        var claimed = await ClaimAsync(keys, Lan(), ("X-PhoneBox-Model", "Pixel 6"));
        Assert.Equal(Lan().Token, claimed.Body!.Value.GetProperty("token").GetString());
        Assert.Equal("shared", claimed.Body.Value.GetProperty("key").GetString());
        // naming a device without saying it keeps a key of its own is not enough either
        Assert.Equal("shared", (await ClaimAsync(keys, Lan(), ("X-PhoneBox-Device", "phone1"))).Body!.Value.GetProperty("key").GetString());
        Assert.Empty(keys.All());
        // with the shared key off it is asked to update, and the code is not used up (checked before the claim)
        var refused = await ClaimAsync(keys, Lan(acceptShared: false), ("X-PhoneBox-Model", "Pixel 6"));
        Assert.Equal(StatusCodes.Status426UpgradeRequired, refused.Status);
        Assert.Contains("Update the PhoneBox app", refused.Body!.Value.GetProperty("error").GetString());
        Assert.True(refused.CodeStillWorks);
    }

    [Fact]
    public async Task AClaimWhenFullIsRefusedBeforeTheCodeIsUsed()
    {
        var keys = Keys();
        for (var i = 0; i < PhoneKeys.MaxPhones; i++) keys.Issue("p" + i, null, "code", PhoneKeys.Replace.None);
        var full = await ClaimAsync(keys, Lan(), (PhoneKeys.PairingHeader, "2"), ("X-PhoneBox-Device", "new1"));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, full.Status);
        Assert.True(full.CodeStillWorks);
    }
}
