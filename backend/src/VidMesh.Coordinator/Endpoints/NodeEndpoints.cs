using Microsoft.EntityFrameworkCore;
using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>Node registration and heartbeats (protocol P2), plus a public node list for the demo/frontend.</summary>
public static class NodeEndpoints
{
    public static IEndpointRouteBuilder MapNodeEndpoints(this IEndpointRouteBuilder app)
    {
        var nodes = app.MapGroup("/nodes").WithTags("Nodes");

        nodes.MapPost("/register", Register).RequireClusterKey()
            .WithSummary("Internal. A node announces itself with the full list of chunks it holds.")
            .Produces(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest);

        nodes.MapPost("/heartbeat", Heartbeat).RequireClusterKey()
            .WithSummary("Internal. A node says it is still alive. 404 = unknown node: it must register again.")
            .Produces(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        nodes.MapGet("/", List) // public: the frontend may show cluster health
            .WithSummary("All known nodes with their liveness.")
            .Produces<IReadOnlyList<NodeStatusDto>>();

        return app;
    }

    private static async Task<IResult> Register(
        RegisterNodeRequest request,
        NodeRegistry registry,
        CoordinatorDb db,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var problem = Validate(request.NodeId, request.Address);
        if (problem is not null)
            return Error(StatusCodes.Status400BadRequest, problem);

        // JSON can omit a field, which leaves it null even though the C# type says non-null.
        if (request.ChunkHashes is null)
            return Error(StatusCodes.Status400BadRequest, "chunkHashes is required");

        if (request.ChunkHashes.Any(h => !ChunkHash.IsValid(h)))
            return Error(StatusCodes.Status400BadRequest, "chunkHashes contains an invalid hash");

        var (added, removed) = await ReconcileAsync(db, request.NodeId, request.ChunkHashes, cancellationToken);

        // Only after the database agrees: a node must not count as registered with stale chunk locations.
        registry.Register(request);

        loggerFactory.CreateLogger("VidMesh.Nodes").LogInformation(
            "{NodeId} registered at {Address}: {Count} chunks (+{Added} new, -{Removed} no longer held)",
            request.NodeId, request.Address, request.ChunkHashes.Length, added, removed);

        return TypedResults.Ok();
    }

    private static IResult Heartbeat(HeartBeatRequest request, NodeRegistry registry)
    {
        var problem = Validate(request.NodeId, request.Address);
        if (problem is not null)
            return Error(StatusCodes.Status400BadRequest, problem);

        return registry.Heartbeat(request)
            ? TypedResults.Ok()
            : Error(StatusCodes.Status404NotFound, "unknown node, register first");
    }

    private static IResult List(NodeRegistry registry) => TypedResults.Ok(registry.GetAll());

    /// <summary>
    /// Makes the database's idea of "what this node holds" equal the node's own list (the node is the authority
    /// about its disk). Adds rows for chunks the node reports that we didn't know, removes rows for chunks it no
    /// longer has. Other nodes' rows are never touched. All in one SaveChanges, which SQLite runs as a transaction.
    /// </summary>
    private static async Task<(int Added, int Removed)> ReconcileAsync(
        CoordinatorDb db, string nodeId, string[] reportedHashes, CancellationToken ct)
    {
        var reported = reportedHashes.ToHashSet(StringComparer.Ordinal); // also drops duplicates in the request
        var known = await db.ChunkLocations.Where(c => c.NodeId == nodeId).ToListAsync(ct);

        var stale = known.Where(c => !reported.Contains(c.Hash)).ToList();
        db.ChunkLocations.RemoveRange(stale);

        var knownHashes = known.Select(c => c.Hash).ToHashSet(StringComparer.Ordinal);
        var missing = reported.Where(h => !knownHashes.Contains(h)).ToList();
        db.ChunkLocations.AddRange(missing.Select(h => new ChunkLocation { Hash = h, NodeId = nodeId }));

        await db.SaveChangesAsync(ct);
        return (missing.Count, stale.Count);
    }

    /// <summary>Returns a message if the id or address is unusable, otherwise null. (JSON can omit fields, leaving them null.)</summary>
    private static string? Validate(string? nodeId, string? address)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || nodeId.Length > 100)
            return "nodeId is required (max 100 characters)";

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return "address must be an absolute http(s) URL";

        return null;
    }

    private static IResult Error(int statusCode, string message)
        => TypedResults.Json(new ErrorResponse(message), statusCode: statusCode);
}
