using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>What the Gateway asks the Coordinator about chunks (protocol P4). All internal: need the cluster key.</summary>
public static class ChunkEndpoints
{
    public static IEndpointRouteBuilder MapChunkEndpoints(this IEndpointRouteBuilder app)
    {
        var chunks = app.MapGroup("/chunks").WithTags("Chunks").RequireClusterKey();

        chunks.MapGet("/{hash}/locations", GetLocations)
            .WithSummary("Which LIVE nodes hold this chunk. 404 if the chunk is unknown; 200 with an empty list if every holder is down.")
            .Produces<IReadOnlyList<ChunkLocationDto>>()
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        chunks.MapPost("/{hash}/report", ReportBadChunk)
            .WithSummary("A reader found this copy missing or corrupt on a node.")
            .Produces(StatusCodes.Status202Accepted)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest);

        // Public (no cluster key): a health summary for the demo and the frontend.
        app.MapGet("/chunks/stats", GetStats)
            .WithTags("Chunks")
            .WithSummary("How many chunks are fully replicated, short of copies, or without any live copy.")
            .Produces<ChunkStatsDto>();

        return app;
    }

    private static async Task<IResult> GetStats(
        CoordinatorDb db, NodeRegistry registry, IOptions<CoordinatorOptions> options, CancellationToken cancellationToken)
    {
        var target = options.Value.ReplicationFactor;
        var analysis = await ReplicationAnalyzer.AnalyzeAsync(db, registry, cancellationToken);

        return TypedResults.Ok(new ChunkStatsDto(
            analysis.ChunksInUse,
            analysis.Chunks.Count(c => c.LiveHolders.Count >= target),
            analysis.Chunks.Count(c => c.LiveHolders.Count > 0 && c.LiveHolders.Count < target),
            analysis.WithoutLiveCopy,
            target,
            registry.GetAlive().Count));
    }

    private static async Task<IResult> GetLocations(string hash, CoordinatorDb db, NodeRegistry registry, CancellationToken cancellationToken)
    {
        if (!ChunkHash.IsValid(hash))
            return Error(StatusCodes.Status400BadRequest, "invalid chunk hash");

        var holders = await db.ChunkLocations.AsNoTracking()
            .Where(c => c.Hash == hash)
            .Select(c => c.NodeId)
            .ToListAsync(cancellationToken);

        // No row at all: nobody ever stored this chunk.
        if (holders.Count == 0)
            return Error(StatusCodes.Status404NotFound, "chunk not found");

        // Rows exist, but only nodes that are alive RIGHT NOW are worth sending a reader to.
        var live = holders
            .Where(registry.IsAlive)
            .Select(nodeId => new ChunkLocationDto(nodeId, registry.GetAddress(nodeId)!))
            .OrderBy(l => l.NodeId, StringComparer.Ordinal)
            .ToList();

        return TypedResults.Ok(live);
    }

    private static async Task<IResult> ReportBadChunk(
        string hash,
        ReportChunkRequest request,
        CoordinatorDb db,
        NodeRegistry registry,
        NodeClient nodes,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!ChunkHash.IsValid(hash))
            return Error(StatusCodes.Status400BadRequest, "invalid chunk hash");

        // JSON can omit fields, leaving them null at runtime.
        if (string.IsNullOrWhiteSpace(request.NodeId))
            return Error(StatusCodes.Status400BadRequest, "nodeId is required");

        var logger = loggerFactory.CreateLogger("VidMesh.Chunks");
        logger.LogWarning("Bad chunk reported: {Hash} on {NodeId} ({Reason})", hash, request.NodeId, request.Reason);

        // 1. Stop sending readers to that copy. It no longer counts, so the next repair pass sees one copy fewer.
        var removed = await db.ChunkLocations.Where(c => c.Hash == hash && c.NodeId == request.NodeId).ExecuteDeleteAsync(cancellationToken);

        // 2. Best effort: remove the bad file from that node, so it doesn't linger (a copy found corrupt is useless).
        //    Failing here is fine: the node may be down, and the row is already gone.
        var address = registry.GetAddress(request.NodeId);
        if (removed > 0 && address is not null)
            await nodes.DeleteChunkAsync(address, hash, cancellationToken);

        return TypedResults.Accepted((string?)null);
    }

    private static IResult Error(int statusCode, string message)
        => TypedResults.Json(new ErrorResponse(message), statusCode: statusCode);
}
