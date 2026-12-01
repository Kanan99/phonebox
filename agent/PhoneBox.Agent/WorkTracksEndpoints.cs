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
        // the cached snapshot only: a phone request never calls GitHub
        app.MapGet(TracksPath, (WorkTracksMonitor tracks, ConfigStore cfg) => Results.Json(tracks.ForPhone(cfg.Get())));
        return app;
    }
}
