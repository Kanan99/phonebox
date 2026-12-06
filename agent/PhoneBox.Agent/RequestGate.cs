namespace PhoneBox.Agent;

/// <summary>
/// Who may reach what, decided by the port a request came in on. It lives here rather than inline in Program.cs so tests
/// can put it in front of real endpoints on real (free) ports, and so a long-lived phone stream can ask it again later.
/// <list type="bullet">
/// <item>Local port (127.0.0.1 only): the Host check blocks DNS rebinding; from browsers only the settings page itself (same
/// origin) is accepted (no CSRF). The phone bridge's paths are refused here: nothing on this computer needs them, and any
/// local process (another user's, a sandboxed app with network access) could otherwise read every copy. For the same
/// reason everything else needs the local key, or the cookie a browser gets for it (see <see cref="LocalAuth"/>).</item>
/// <item>The phone's USB tunnel ends on a port of its own (UsbLink): every app on the phone can reach the tunnel, so it is
/// TLS with the certificate the app pins (handed over adb), needs the key the PhoneBox app made (read over adb), and serves
/// only the phone API.</item>
/// <item>The optional Wi-Fi port only serves the phone API, only over TLS, and only with a phone's own key (or the old
/// shared key while Settings still accepts it); a revoked key is refused at once and ends what that phone has open.</item>
/// <item>The coding-agent hooks' own listener (see <see cref="HookTransport"/>): a Unix socket in a private folder, or a
/// loopback TLS port whose key the hooks pin. It serves the hooks' endpoints alone, with the local key.</item>
/// </list>
/// </summary>
/// <param name="lanPort">The Wi-Fi listener's port, or null when the agent did not open one.</param>
/// <param name="spotifyCallback">True for the browser's return from the Spotify sign-in, which a foreign site starts.</param>
internal sealed class RequestGate(int localPort, string[] sameOrigins, UsbLink usb, int? lanPort, ConfigStore config,
    Func<HttpContext, bool> spotifyCallback, ILogger log, LocalAuth localAuth)
{
    /// <summary>
    /// True when the request came from the iOS companion app, either by the explicit <c>X-PhoneBox-Platform: ios</c>
    /// header or by an Apple device identifier in <c>X-PhoneBox-Model</c> (for builds before the platform header existed).
    /// </summary>
    internal static bool IsIosApp(IHeaderDictionary headers)
    {
        if (headers.TryGetValue("X-PhoneBox-Platform", out var platform)
            && string.Equals(platform.ToString().Trim(), "ios", StringComparison.OrdinalIgnoreCase))
            return true;
        if (headers.TryGetValue("X-PhoneBox-Model", out var model))
        {
            var m = model.ToString().Trim();
            if (m.StartsWith("iOS ", StringComparison.OrdinalIgnoreCase)
                || m.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase)
                || m.StartsWith("iPad", StringComparison.OrdinalIgnoreCase)
                || m.StartsWith("iPod", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The phone bridge's phone-only namespace: reached only through the USB tunnel or the Wi-Fi port, with the phone's key.
    /// <c>/api/bridge/notification/test</c> is the Settings page's local test button (not on the Wi-Fi allow-list in Lan.cs).
    /// </summary>
    public static bool IsBridgePath(PathString path) =>
        path.StartsWithSegments("/api/bridge") && !path.Equals("/api/bridge/notification/test", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True while a request on this port with this key may reach a phone path: the USB key check or the Wi-Fi check, the
    /// same ones <see cref="InvokeAsync"/> makes. A stream that stays open asks again with what its request carried, so a
    /// key that is revoked (a phone's key revoked in Settings, a new shared key, Wi-Fi turned off, a phone unplugged) ends
    /// it. Never true for the local port.
    /// </summary>
    public bool PhoneAllowed(int port, bool isHttps, string method, PathString path, string origin, string? authorization)
    {
        if (!isHttps) return false;
        if (port == usb.Port) return usb.Authorize(method, path, origin, authorization) == UsbLink.Access.Allowed;
        if (lanPort is { } wifi && port == wifi)
            return Lan.AuthorizeRequest(config.Get().Lan, Phones, method, path, origin, authorization, null, out _) == Lan.LanAccess.Phone;
        return false;
    }

    /// <summary>The local port (127.0.0.1, the local key or a browser session): endpoints that serve it and the phones tell them apart by it.</summary>
    internal int LocalPort => localPort;

    /// <summary>The phones' own Wi-Fi keys (see <see cref="PhoneKeys"/>); in memory only unless Program.cs hands over the agent's.</summary>
    internal PhoneKeys Phones { get; init; } = new();

    /// <summary>Limits keyless pairing claims over Wi-Fi per address (see <see cref="PairingClaimLimiter"/>).</summary>
    internal PairingClaimLimiter ClaimLimiter { get; init; } = new();

    /// <summary>
    /// A request let in with the webhook key (on Wi-Fi or the local port) that writes a key MQTT owns: answered here with
    /// 403 and the reason, so the sender sees why (see <see cref="Lan.WebhookWriteRefusal"/>).
    /// </summary>
    private async Task<bool> RefusedWebhookWriteAsync(HttpContext ctx)
    {
        if (Lan.WebhookWriteRefusal(config.Get().Mqtt, ctx.Request.Method, ctx.Request.Path) is not { } error) return false;
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.WriteAsJsonAsync(new { error });
        return true;
    }

    public async Task InvokeAsync(HttpContext ctx, Func<Task> next)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        IDisposable? session = null; // a browser session's request ends when the session does
        if (HookTransport.OnHookListener(ctx))
        {
            // a coding-agent hook that made sure it reached this agent: its endpoints only, with the local key, and never
            // taken as the phone (nothing below runs for it)
            if (!localAuth.AdmitHook(ctx)) return;
            await next();
            return;
        }
        if (ctx.Connection.LocalPort == usb.Port && ctx.Request.IsHttps)
        {
            // the phone over USB: only with its app's key, and only the paths the phone uses
            var access = usb.Authorize(ctx.Request.Method, ctx.Request.Path, origin, ctx.Request.Headers.Authorization);
            if (access != UsbLink.Access.Allowed)
            {
                ctx.Response.StatusCode = access == UsbLink.Access.Unauthorized ? StatusCodes.Status401Unauthorized : StatusCodes.Status403Forbidden;
                return;
            }
        }
        else if (lanPort is { } wifi && ctx.Connection.LocalPort == wifi && ctx.Request.IsHttps)
        {
            // The phone's key opens the panel API; the separate webhook key only sends to the webhook endpoints (never
            // reads or deletes pushed values), in a header or, for senders that cannot set headers, in ?token= (URLs end
            // up in logs, so it must not be the phone's key).
            var lan = config.Get().Lan;
            var access = Lan.AuthorizeRequest(lan, Phones, ctx.Request.Method, ctx.Request.Path, origin,
                ctx.Request.Headers.Authorization, ctx.Request.Query["token"], out var phone);
            if (access == Lan.LanAccess.Denied)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (access is Lan.LanAccess.PairingClaim or Lan.LanAccess.Webhook)
            {
                if (access == Lan.LanAccess.Webhook && await RefusedWebhookWriteAsync(ctx)) return;
                // pairing claims and webhooks must not touch phone registry, app version or "phone connected" updates
                if (access == Lan.LanAccess.PairingClaim)
                {
                    // keyless, so anyone on the Wi-Fi can send it: a few a minute per address, then 429 (a wrong code no
                    // longer ends the pairing, see PairingCodes, so this is what keeps guessing slow)
                    if (!ClaimLimiter.Allow(ctx.Connection.RemoteIpAddress))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        ctx.Response.Headers.RetryAfter = "60";
                        ctx.Response.Headers.CacheControl = "no-store";
                        return;
                    }
                    ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 1024;
                }
                ctx.Response.Headers.CacheControl = "no-store";
                await next();
                return;
            }
            if (phone is not null)
            {
                ctx.Items[PhoneKeys.PhoneItem] = phone;
                // The key says which phone this is. The id the request names is replaced with the one fixed at pairing, so
                // everything downstream that reads X-PhoneBox-Device (its pages, which widgets may act, the phone list)
                // sees that phone, and a phone cannot pass for another by sending another id. A request that names none
                // (the trackpad's hand-written WebSocket upgrade, which sends no model either) is left without one, so it
                // does not overwrite the phone's entry in the phone list with an empty model.
                var bound = Phones.Seen(phone, ctx.Request.Headers["X-PhoneBox-Device"].ToString());
                if (ctx.Request.Headers.ContainsKey("X-PhoneBox-Device"))
                {
                    if (bound is not null) ctx.Request.Headers["X-PhoneBox-Device"] = bound;
                    else ctx.Request.Headers.Remove("X-PhoneBox-Device");
                }
                // the same item a browser session's request carries: when the key is revoked, the response is cut off and
                // a WebSocket (the trackpad) closed, so a revoked phone keeps nothing open
                ctx.Items[LocalAuth.SessionEndItem] = Phones.EndOf(phone);
            }
            else
            {
                ctx.Items[PhoneKeys.SharedKeyItem] = true;
                Phones.SharedKeySeen(ctx.Request.Headers["X-PhoneBox-Model"].ToString());
                ctx.Items[LocalAuth.SessionEndItem] = Phones.SharedKeyEnd;
            }
            session = localAuth.BindToSession(ctx);
        }
        else
        {
            var host = ctx.Request.Host.Host;
            if ((host != "127.0.0.1" && host != "localhost") || (origin != "" && !sameOrigins.Contains(origin))
                || IsBridgePath(ctx.Request.Path)
                || (!spotifyCallback(ctx) && BrowserGuard.IsForeign(ctx.Request.Headers["Sec-Fetch-Site"], ctx.Request.Headers["Sec-Fetch-Mode"], ctx.Request.Method, ctx.Request.Path)))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var admission = await localAuth.AdmitAsync(ctx, spotifyCallback(ctx), config.Get().Lan);
            if (admission == LocalAuth.Admission.Answered) return;
            if (admission == LocalAuth.Admission.Open)
            {
                if (LocalAuth.CameWithWebhookKey(ctx) && await RefusedWebhookWriteAsync(ctx)) return;
                // let in without the local key (the page's files, a webhook with its own key): it must not act as the phone
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.Headers["X-Frame-Options"] = ctx.Request.Path.StartsWithSegments("/panel") ? "SAMEORIGIN" : "DENY";
                await next();
                return;
            }
            session = localAuth.BindToSession(ctx);
        }
        // any request from the app shows the phone is there, not only a state poll: an app on the live stream polls
        // nothing, and a stream that is not yet (or no longer) open must not hide the phone from a permission prompt (#497)
        if (ctx.Request.Headers.ContainsKey("X-PhoneBox-App"))
            Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (ctx.Request.Headers.TryGetValue("X-PhoneBox-Device", out var device))
        {
            var problem = PhoneRegistry.Touch(device.ToString(), ctx.Request.Headers["X-PhoneBox-Model"].ToString(),
                ctx.Connection.LocalPort == usb.Port ? "USB" : ctx.Connection.LocalPort == localPort ? "local" : "Wi-Fi", ctx.Request.Headers["X-PhoneBox-WebView"].ToString());
            if (problem is not null) log.LogWarning("WebView: {Problem}", problem);
        }
        // Only Android app versions are compared against the APK release in UpdateService.Status(): the iOS app has its
        // own version (e.g. 0.1.0), and storing it here would show false update prompts and reinstall the Android APK (#604).
        if (!IsIosApp(ctx.Request.Headers) && ctx.Request.Headers.TryGetValue("X-PhoneBox-App", out var appVersion) && appVersion.ToString().Length is > 0 and < 32)
            UpdateService.AppVersion = appVersion.ToString();
        ctx.Response.Headers.CacheControl = "no-store";
        // only the panel may be framed, and only by the settings page itself (the live preview)
        ctx.Response.Headers["X-Frame-Options"] = ctx.Request.Path.StartsWithSegments("/panel") ? "SAMEORIGIN" : "DENY";
        using (session) await next();
    }
}
