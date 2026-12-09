using VidMesh.Shared;

namespace VidMesh.Gateway;

/// <summary>Chunk delivery to players. Public: the browser's player calls it for every segment in the playlist.</summary>
public static class ChunkEndpoints
{
    public static IEndpointRouteBuilder MapChunkEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/chunks/{hash}", GetChunk)
            .WithTags("Playback")
            .WithSummary("One verified video segment. The X-Served-By header says which node (or the cache) delivered it.")
            .Produces(StatusCodes.Status200OK, contentType: "video/mp2t")
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ErrorResponse>(StatusCodes.Status502BadGateway);

        return app;
    }

    private static async Task<IResult> GetChunk(string hash, ChunkFetcher fetcher, HttpResponse response, CancellationToken cancellationToken)
    {
        // The playlist links segments as "<hash>.ts" (players want an extension); the bare hash works too.
        if (hash.EndsWith(".ts", StringComparison.Ordinal))
            hash = hash[..^3];

        if (!ChunkHash.IsValid(hash))
            return Error(StatusCodes.Status400BadRequest, "invalid chunk hash");

        var result = await fetcher.FetchAsync(hash, cancellationToken);

        switch (result.Status)
        {
            case FetchStatus.Ok:
                response.Headers["X-Served-By"] = result.ServedBy;
                // A chunk is named after its own hash, so its content can never change: the browser may keep it forever.
                response.Headers.CacheControl = "public, max-age=31536000, immutable";
                return TypedResults.Bytes(result.Bytes!, "video/mp2t", enableRangeProcessing: true);

            case FetchStatus.NotFound:
                return Error(StatusCodes.Status404NotFound, result.Error!);

            default:
                return Error(StatusCodes.Status502BadGateway, result.Error!);
        }
    }

    private static IResult Error(int statusCode, string message)
        => TypedResults.Json(new ErrorResponse(message), statusCode: statusCode);
}
