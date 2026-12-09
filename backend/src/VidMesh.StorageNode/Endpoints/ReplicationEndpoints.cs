using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.StorageNode;

/// <summary>Repair (protocol P6): the Coordinator orders this node to fetch a copy of a chunk from another node.</summary>
public static class ReplicationEndpoints
{
    public static IEndpointRouteBuilder MapReplicationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/replicate", Replicate)
            .RequireClusterKey()
            .WithTags("Replication")
            .WithSummary("Internal. Fetch the chunk from another node, verify it, and store it.")
            .Produces(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorResponse>(StatusCodes.Status502BadGateway)
            .Produces<ErrorResponse>(StatusCodes.Status507InsufficientStorage);

        return app;
    }

    private static async Task<IResult> Replicate(
        ReplicateRequest request,
        ChunkStore store,
        IHttpClientFactory httpClients,
        IOptions<NodeOptions> options,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        // JSON can omit fields, leaving them null at runtime.
        if (!ChunkHash.IsValid(request.Hash))
            return Error(StatusCodes.Status400BadRequest, "invalid chunk hash");

        if (!Uri.TryCreate(request.SourceNode, UriKind.Absolute, out var source) || source.Scheme is not ("http" or "https"))
            return Error(StatusCodes.Status400BadRequest, "sourceNode must be an absolute http(s) URL");

        // Already here: nothing to do. This also makes the order safe to repeat.
        if (store.Exists(request.Hash))
            return TypedResults.Ok();

        var logger = loggerFactory.CreateLogger("VidMesh.Replication");
        byte[] bytes;
        try
        {
            // The bytes travel directly node-to-node; the Coordinator only gave the order.
            var peers = httpClients.CreateClient("peers");
            using var response = await peers.GetAsync($"{request.SourceNode.TrimEnd('/')}/chunks/{request.Hash}", cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Replication of {Hash} failed: source {Source} answered HTTP {Status}", request.Hash, request.SourceNode, (int)response.StatusCode);
                return Error(StatusCodes.Status502BadGateway, "source node could not provide the chunk");
            }

            var maxBytes = options.Value.MaxChunkMb * 1024L * 1024L;
            if (response.Content.Headers.ContentLength > maxBytes)
                return Error(StatusCodes.Status502BadGateway, "source chunk is larger than the allowed maximum");

            bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Replication of {Hash} failed: source {Source} unreachable: {Reason}", request.Hash, request.SourceNode, ex.Message);
            return Error(StatusCodes.Status502BadGateway, "source node unreachable");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Replication of {Hash} failed: source {Source} too slow", request.Hash, request.SourceNode);
            return Error(StatusCodes.Status502BadGateway, "source node did not answer in time");
        }

        // SaveAsync hashes the bytes itself: a corrupt or lying source can't make us store a bad copy.
        var result = await store.SaveAsync(request.Hash, bytes, cancellationToken);
        switch (result)
        {
            case SaveResult.Created:
                logger.LogInformation("Replicated chunk {Hash} from {Source} ({Size} bytes)", request.Hash, request.SourceNode, bytes.Length);
                return TypedResults.Ok();
            case SaveResult.AlreadyExists:
                return TypedResults.Ok();
            case SaveResult.HashMismatch:
                logger.LogWarning("Replication of {Hash}: source {Source} sent corrupt data, discarded", request.Hash, request.SourceNode);
                return Error(StatusCodes.Status422UnprocessableEntity, "source sent data that does not match the hash");
            default:
                return Error(StatusCodes.Status507InsufficientStorage, "disk full");
        }
    }

    private static IResult Error(int statusCode, string message)
        => TypedResults.Json(new ErrorResponse(message), statusCode: statusCode);
}

public static class PeerClientExtensions
{
    /// <summary>The client a node uses to fetch chunks from other nodes: 10 s timeout, cluster key added.</summary>
    public static IServiceCollection AddPeerClient(this IServiceCollection services)
    {
        services.AddHttpClient("peers", client => client.Timeout = TimeSpan.FromSeconds(10))
            .AddHttpMessageHandler<ClusterKeyHandler>();
        return services;
    }
}
