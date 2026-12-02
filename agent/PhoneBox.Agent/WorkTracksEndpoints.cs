namespace PhoneBox.Agent;

/// <summary>
/// The Work tracks endpoints, kept out of Program.cs (one registration line there). Under /api/work, which
/// <see cref="Lan.AllowedOverLan"/> (and so the USB link) already serves to the paired phone: no gate change.
/// </summary>
public static class WorkTracksEndpoints
{
    public const string TracksPath = "/api/work/tracks";

    public static IEndpointRouteBuilder MapWorkTracks(this IEndpointRouteBuilder app)
    {
        // the cached snapshot only: a phone request never calls GitHub. ?widget=pageId/widgetId adds that widget's own
        // sections and errors (the agent's reading of its lines); without it, or for an unknown widget, every widget's errors
        app.MapGet(TracksPath, (WorkTracksMonitor tracks, ConfigStore cfg, HttpRequest req, string? widget) =>
            Results.Json(tracks.ForPhone(cfg.Get(), req.Headers["X-PhoneBox-Device"].ToString(), widget)));
        return app;
    }
}
