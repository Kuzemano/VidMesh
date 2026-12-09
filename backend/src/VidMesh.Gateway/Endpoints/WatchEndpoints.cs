using VidMesh.Shared;

namespace VidMesh.Gateway;

/// <summary>The HLS playlist of a video. Public: the browser's player calls it.</summary>
public static class WatchEndpoints
{
    public static IEndpointRouteBuilder MapWatchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/watch/{videoId}/index.m3u8", GetPlaylist)
            .WithTags("Playback")
            .WithSummary("The HLS playlist of a Ready video. Give this URL to hls.js (it is the video's playbackUrl).")
            .Produces(StatusCodes.Status200OK, contentType: "application/vnd.apple.mpegurl")
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        return app;
    }

    private static async Task<IResult> GetPlaylist(string videoId, ManifestCache manifests, ChunkFetcher fetcher, CancellationToken cancellationToken)
    {
        var result = await manifests.GetAsync(videoId, cancellationToken);

        if (result is { Status: LookupStatus.Ok, Manifest: not null })
            fetcher.WarmUpInBackground(videoId, result.Manifest.Segments.Select(s => s.Hash));

        return result.Status switch
        {
            LookupStatus.Ok => TypedResults.Text(PlaylistBuilder.Build(result.Manifest!), "application/vnd.apple.mpegurl"),
            LookupStatus.NotFound => Error(StatusCodes.Status404NotFound, "video not found"),
            LookupStatus.NotReady => Error(StatusCodes.Status409Conflict, "video not ready"),
            _ => Error(StatusCodes.Status503ServiceUnavailable, "coordinator unavailable")
        };
    }

    private static IResult Error(int statusCode, string message)
        => TypedResults.Json(new ErrorResponse(message), statusCode: statusCode);
}
