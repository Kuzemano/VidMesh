using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.StorageNode;

/// <summary>The chunk endpoints (protocols P3 and P5). All are internal: they need the X-Cluster-Key header.</summary>
public static class ChunkEndpoints
{
    private const string ChunkContentType = "video/mp2t";

    public static IEndpointRouteBuilder MapChunkEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/chunks")
            .WithTags("Chunks")
            .RequireClusterKey();

        group.MapPut("/{hash}", Put)
            .WithSummary("Store a chunk (raw bytes in the body). The node verifies the hash itself.")
            .Accepts<byte[]>("application/octet-stream", "*/*") // documented as octet-stream, but any content type is accepted
            .Produces(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status413PayloadTooLarge)
            .Produces<ErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorResponse>(StatusCodes.Status507InsufficientStorage);

        group.MapGet("/{hash}", Get)
            .WithSummary("Download a chunk.")
            .Produces(StatusCodes.Status200OK, contentType: ChunkContentType)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        group.MapDelete("/{hash}", Delete)
            .WithSummary("Delete a chunk. Safe to repeat: always 204.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest);

        group.MapGet("/", List)
            .WithSummary("List the hashes of all stored chunks.")
            .Produces<IReadOnlyList<string>>();

        return app;
    }

    private static async Task<IResult> Put(
        string hash,
        HttpContext http,
        Stream body,
        ChunkStore store,
        IOptions<NodeOptions> options,
        CancellationToken cancellationToken)
    {
        if (!ChunkHash.IsValid(hash))
            return Error(StatusCodes.Status400BadRequest, "invalid chunk hash");

        var maxBytes = options.Value.MaxChunkMb * 1024L * 1024L;

        // Keep Kestrel's own limit (default ~30 MB) in step with our setting, whichever is larger.
        var limitFeature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limitFeature is { IsReadOnly: false })
            limitFeature.MaxRequestBodySize = maxBytes;

        // Cheap rejection before reading a single byte, when the client announced the size.
        if (http.Request.ContentLength > maxBytes)
            return TooLarge(options.Value.MaxChunkMb);

        byte[]? bytes;
        try
        {
            bytes = await ReadBoundedAsync(body, maxBytes, http.Request.ContentLength, cancellationToken);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge(options.Value.MaxChunkMb);
        }

        if (bytes is null)
            return TooLarge(options.Value.MaxChunkMb); // no Content-Length announced and it still ran over

        return await store.SaveAsync(hash, bytes, cancellationToken) switch
        {
            SaveResult.Created => TypedResults.Created($"/chunks/{hash}"),
            SaveResult.AlreadyExists => TypedResults.Ok(),
            SaveResult.HashMismatch => Error(StatusCodes.Status422UnprocessableEntity, "hash mismatch"),
            SaveResult.DiskFull => Error(StatusCodes.Status507InsufficientStorage, "disk full"),
            _ => Error(StatusCodes.Status500InternalServerError, "internal error")
        };
    }

    private static IResult Get(string hash, ChunkStore store)
    {
        if (!ChunkHash.IsValid(hash))
            return Error(StatusCodes.Status400BadRequest, "invalid chunk hash");

        var stream = store.OpenRead(hash);
        return stream is null
            ? Error(StatusCodes.Status404NotFound, "chunk not found")
            : TypedResults.File(stream, ChunkContentType); // streamed from disk; the framework disposes the stream
    }

    private static IResult Delete(string hash, ChunkStore store)
    {
        if (!ChunkHash.IsValid(hash))
            return Error(StatusCodes.Status400BadRequest, "invalid chunk hash");

        store.Delete(hash);
        return TypedResults.NoContent();
    }

    private static IResult List(ChunkStore store) => TypedResults.Ok(store.ListAll());

    /// <summary>Reads the body fully, but gives up (returns null) as soon as it exceeds <paramref name="maxBytes"/>.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(Stream body, long maxBytes, long? announcedLength, CancellationToken ct)
    {
        using var buffer = announcedLength is > 0
            ? new MemoryStream((int)announcedLength.Value)
            : new MemoryStream();

        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                return null;

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static IResult TooLarge(int maxChunkMb)
        => Error(StatusCodes.Status413PayloadTooLarge, $"chunk exceeds the {maxChunkMb} MB limit");

    private static IResult Error(int statusCode, string message)
        => TypedResults.Json(new ErrorResponse(message), statusCode: statusCode);
}
