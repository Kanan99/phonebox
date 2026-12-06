using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The Sentry endpoints, kept out of Program.cs (one registration line there). Every one sits behind the request gate
/// (<see cref="RequestGate"/>) and then asks who is calling:
/// <list type="bullet">
/// <item>This computer: the local port with the local key or a signed-in browser. It reads everything, commands every
/// phone and may forget one. The webhook key opens none of it, here or over Wi-Fi: it only sends (push, notify, goto,
/// refresh).</item>
/// <item>A phone: the USB tunnel with the app's key, or Wi-Fi with a key of its own. Its device id is the one its key
/// proves (for Wi-Fi the paired record's, see <see cref="PhoneKeys"/>; over USB the id the app sends, which the USB key
/// vouches for), never a field of a body or a query. It sends its own state, events and photos, commands only itself,
/// and reads every phone's status, log and photos (a panel may show another phone's camera). The old shared Wi-Fi key
/// proves no device, so it opens none of Sentry.</item>
/// </list>
/// </summary>
internal static class SentryEndpoints
{
    public const string Prefix = "/api/sentry";

    internal enum Caller { Local, Phone }

    internal readonly record struct Who(Caller Caller, string? Device);

    private static IResult Refuse(int status, string error) => Results.Json(new { error }, statusCode: status);

    /// <summary>Who the request is (see the class summary), or the answer that refuses it.</summary>
    internal static (Who Who, IResult? Refusal) Identify(HttpContext ctx, RequestGate gate)
    {
        var req = ctx.Request;
        if (gate.PhoneAllowed(ctx.Connection.LocalPort, req.IsHttps, req.Method, req.Path, req.Headers.Origin.ToString(), req.Headers.Authorization.ToString()))
        {
            if (PhoneKeys.CameWithSharedKey(ctx)) return (default, Refuse(StatusCodes.Status403Forbidden, "Sentry needs a key of this phone's own: update the app or pair again"));
            // the gate put the paired record's id in the header (Wi-Fi); over USB it is the id the app sent
            var header = PhoneKeys.CleanDevice(req.Headers["X-PhoneBox-Device"].ToString());
            var device = PhoneKeys.Of(ctx) is { } phone ? PhoneKeys.CleanDevice(phone.Device) ?? header : header;
            return device is null ? (default, Refuse(StatusCodes.Status400BadRequest, "no device id")) : (new(Caller.Phone, device), null);
        }
        if (ctx.Connection.LocalPort == gate.LocalPort && !req.IsHttps && !HookTransport.OnHookListener(ctx)
            && !LocalAuth.IsGuest(ctx) && !LocalAuth.CameWithWebhookKey(ctx))
            return (new(Caller.Local, null), null);
        return (default, Refuse(StatusCodes.Status403Forbidden, "not allowed here"));
    }

    public static IEndpointRouteBuilder MapSentry(this IEndpointRouteBuilder app, RequestGate gate)
    {
        // ---- the phone's own: its state, its events, its photos
        app.MapGet(Prefix + "/state", (HttpContext ctx, SentryService sentry) =>
        {
            var (who, refused) = Identify(ctx, gate);
            if (refused is not null) return refused;
            if (who.Caller != Caller.Phone) return Refuse(StatusCodes.Status403Forbidden, "for the phone's Sentry service");
            return Results.Json(sentry.State(who.Device!, ctx.Request.Headers["X-PhoneBox-Model"].ToString()));
        });
        app.MapPost(Prefix + "/event", async (HttpContext ctx, SentryService sentry, ConfigStore cfg) =>
        {
            var (who, refused) = Identify(ctx, gate);
            if (refused is not null) return refused;
            if (who.Caller != Caller.Phone) return Refuse(StatusCodes.Status403Forbidden, "for the phone's Sentry service");
            var (body, tooLarge) = await ReadBoundedAsync(ctx.Request, SentryService.MaxEventBytes);
            if (tooLarge) return Refuse(StatusCodes.Status413PayloadTooLarge, "request too large");
            if (ParseEvent(body!) is not { } e) return Refuse(StatusCodes.Status400BadRequest, "give a type, at, and optionally a value and a detail");
            return Answer(sentry.Record(who.Device!, ctx.Request.Headers["X-PhoneBox-Model"].ToString(), e.Type, e.At, e.Value, e.Detail));
        });
        // One path for two things, as the phone and the panel know it: with a photo (image/jpeg, or a reason) it is the
        // phone's upload, without one the request for a photo.
        app.MapPost(Prefix + "/snapshot", async (HttpContext ctx, SentryService sentry, ConfigStore cfg, string? reason, string? id, string? device) =>
        {
            var (who, refused) = Identify(ctx, gate);
            if (refused is not null) return refused;
            if (reason is null && !IsJpegType(ctx.Request.ContentType)) return Command(who, SentryService.TakeSnapshot, device, sentry);
            if (who.Caller != Caller.Phone) return Refuse(StatusCodes.Status403Forbidden, "photos come from the phone's Sentry service");
            if (!cfg.Get().Sentry.Enabled) return Refuse(StatusCodes.Status403Forbidden, "off");
            if (!IsJpegType(ctx.Request.ContentType)) return Refuse(StatusCodes.Status415UnsupportedMediaType, "send image/jpeg");
            if (reason is null || !SentryService.Reasons.Contains(reason)) return Refuse(StatusCodes.Status400BadRequest, "reason: motion, request or tamper");
            var (jpeg, tooLarge) = await ReadBoundedAsync(ctx.Request, SentryService.MaxSnapshotBytes);
            if (tooLarge) return Refuse(StatusCodes.Status413PayloadTooLarge, "photo too large");
            if (!SentryService.LooksLikeJpeg(jpeg)) return Refuse(StatusCodes.Status400BadRequest, "not a JPEG");
            // the id of the request it answers, a token the agent made; empty for a photo taken on the phone itself
            return Answer(sentry.StoreSnapshot(who.Device!, ctx.Request.Headers["X-PhoneBox-Model"].ToString(), reason, RequestId(id), jpeg!));
        });

        // ---- commands
        app.MapPost(Prefix + "/arm", (HttpContext ctx, SentryService sentry, string? device) =>
        {
            var (who, refused) = Identify(ctx, gate);
            return refused ?? Command(who, SentryService.Arm, device, sentry);
        });
        app.MapPost(Prefix + "/disarm", (HttpContext ctx, SentryService sentry, string? device) =>
        {
            var (who, refused) = Identify(ctx, gate);
            return refused ?? Command(who, SentryService.Disarm, device, sentry);
        });

        // ---- reading: this computer, and the phones (a panel may show any phone's)
        app.MapGet(Prefix + "/status", (HttpContext ctx, SentryService sentry) =>
            Identify(ctx, gate).Refusal ?? Results.Json(sentry.Status()));
        app.MapGet(Prefix + "/events", (HttpContext ctx, SentryService sentry, string? device, int? limit) =>
        {
            if (Identify(ctx, gate).Refusal is { } refused) return refused;
            if (device is not null && PhoneKeys.CleanDevice(device) is null) return Refuse(StatusCodes.Status400BadRequest, "no such phone");
            return Results.Json(sentry.Events(device, limit ?? 50));
        });
        app.MapGet(Prefix + "/snapshot/latest", (HttpContext ctx, SentryService sentry, string? device) => Picture(ctx, sentry, device, 0));
        app.MapGet(Prefix + "/snapshot/{n:int}", (HttpContext ctx, SentryService sentry, string? device, int n) => Picture(ctx, sentry, device, n));

        // ---- this computer only (not on the phones' allow-list either): forget a phone, its log and its photos
        app.MapPost(Prefix + "/forget", (HttpContext ctx, SentryService sentry, string? device) =>
        {
            var (who, refused) = Identify(ctx, gate);
            if (refused is not null) return refused;
            if (who.Caller != Caller.Local) return Refuse(StatusCodes.Status403Forbidden, "only on this computer");
            if (PhoneKeys.CleanDevice(device) is not { } id) return Refuse(StatusCodes.Status400BadRequest, "give a device");
            return sentry.Forget(id) ? Results.Ok(new { ok = true }) : Refuse(StatusCodes.Status404NotFound, "no such phone");
        });
        return app;

        IResult Picture(HttpContext ctx, SentryService sentry, string? device, int n)
        {
            var (who, refused) = Identify(ctx, gate);
            if (refused is not null) return refused;
            if (device is not null && PhoneKeys.CleanDevice(device) is null) return Refuse(StatusCodes.Status400BadRequest, "no such phone");
            // a phone that names none means itself; this computer means the newest of any phone
            var shot = sentry.Snapshot(device ?? who.Device, n);
            if (shot is null) return Refuse(StatusCodes.Status404NotFound, "no photo");
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Sentry-At"] = shot.At.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ctx.Response.Headers["X-Sentry-Reason"] = shot.Reason;
            ctx.Response.Headers["X-Sentry-Device"] = shot.Device;
            return Results.Bytes(shot.Jpeg, "image/jpeg");
        }
    }

    /// <summary>
    /// Arm, disarm or a photo request. A phone commands only itself (no device, or its own); this computer names one
    /// phone or, with none, every phone that runs Sentry.
    /// </summary>
    internal static IResult Command(Who who, string action, string? device, SentryService sentry)
    {
        if (device is not null && PhoneKeys.CleanDevice(device) is null) return Refuse(StatusCodes.Status400BadRequest, "no such phone");
        if (who.Caller == Caller.Phone)
        {
            if (device is not null && device != who.Device) return Refuse(StatusCodes.Status403Forbidden, "a phone may only command its own Sentry");
            device = who.Device;
        }
        var (devices, status, error) = sentry.Command(action, device, addUnknown: true, who.Caller == Caller.Phone ? "from the phone" : "from this computer");
        return error is not null ? Refuse(status, error) : Results.Json(new { devices });
    }

    private static IResult Answer(SentryResult result) => result switch
    {
        SentryResult.Ok or SentryResult.Ignored => Results.NoContent(),
        SentryResult.Off => Refuse(StatusCodes.Status403Forbidden, "off"),
        SentryResult.Invalid => Refuse(StatusCodes.Status400BadRequest, "invalid"),
        SentryResult.TooMany => Results.Json(new { error = "too many" }, statusCode: StatusCodes.Status429TooManyRequests),
        SentryResult.Full => Refuse(StatusCodes.Status409Conflict, "too many phones run Sentry: forget one in Settings first"),
        _ => Refuse(StatusCodes.Status500InternalServerError, "could not save"),
    };

    /// <summary>A photo request's id as the phone echoes it ([A-Za-z0-9_.:-], at most 64), or null for none or anything else.</summary>
    internal static string? RequestId(string? id) =>
        id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ':' or '-') ? id : null;

    private static bool IsJpegType(string? contentType) =>
        contentType is not null && contentType.Split(';')[0].Trim().Equals("image/jpeg", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads at most <paramref name="max"/> bytes, also for a chunked request that states no length: a stated length over
    /// the limit is refused before anything is read, and a body that turns out longer is refused once one byte more came.
    /// </summary>
    internal static async Task<(byte[]? Bytes, bool TooLarge)> ReadBoundedAsync(HttpRequest req, int max)
    {
        if (req.ContentLength > max) return (null, true);
        var buf = new byte[(int)Math.Min(req.ContentLength ?? max, max) + 1];
        var n = 0;
        while (n < buf.Length)
        {
            var count = await req.Body.ReadAsync(buf.AsMemory(n), req.HttpContext.RequestAborted);
            if (count == 0) break;
            n += count;
        }
        return n > max ? (null, true) : (buf[..n], false);
    }

    /// <summary>
    /// <c>{ type, at, value?, detail? }</c>: a known type, the phone's time as whole unix milliseconds, a number (or
    /// nothing) and a text (or nothing). Anything else in it is ignored; a body that is not one gives null.
    /// </summary>
    internal static (string Type, long At, double? Value, string? Detail)? ParseEvent(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String || t.GetString() is not { } type
                || !SentryService.EventTypes.Contains(type))
                return null;
            if (!root.TryGetProperty("at", out var a) || a.ValueKind != JsonValueKind.Number || !a.TryGetInt64(out var at) || at <= 0) return null;
            double? value = null;
            if (root.TryGetProperty("value", out var v) && v.ValueKind != JsonValueKind.Null)
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d) || !double.IsFinite(d)) return null;
                value = d;
            }
            string? detail = null;
            if (root.TryGetProperty("detail", out var de) && de.ValueKind != JsonValueKind.Null)
            {
                if (de.ValueKind != JsonValueKind.String) return null;
                detail = de.GetString();
            }
            return (type, at, value, detail);
        }
        catch (JsonException) { return null; }
        // text that is not valid Unicode (a lone surrogate escape): a request error, not a 500
        catch (InvalidOperationException) { return null; }
    }
}
