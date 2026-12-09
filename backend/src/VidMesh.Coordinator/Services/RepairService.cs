using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>
/// Keeps every chunk at its target number of LIVE copies. Every few seconds it finds chunks of finished videos that have
/// too few live copies (a node died, a copy was found corrupt) and orders another node to copy them from a holder.
/// ONLY the Coordinator decides who copies what, so two nodes can never repair the same chunk at once.
/// </summary>
public class RepairService(
    IServiceScopeFactory scopeFactory,
    NodeRegistry registry,
    IOptions<CoordinatorOptions> options,
    ILogger<RepairService> logger) : BackgroundService
{
    /// <summary>One chunk: every node with a row for it, and which of those are alive right now.</summary>
    private sealed record Chunk(string Hash, HashSet<string> Holders, List<string> LiveHolders);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.RepairIntervalSeconds)));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RepairOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // An unhandled exception in a BackgroundService stops the whole application.
                    logger.LogError(ex, "Repair pass failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task RepairOnceAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var target = settings.ReplicationFactor;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CoordinatorDb>();
        var nodes = scope.ServiceProvider.GetRequiredService<NodeClient>();

        // 1. Where does every chunk stand? Only chunks used by a READY video count: chunks of failed or unfinished
        //    uploads are ignored (an unfinished video has no segment rows yet, so repair never races the upload worker).
        var rows = await db.ChunkLocations.AsNoTracking()
            .Where(c => db.Segments.Any(s => s.Hash == c.Hash && s.Video!.Status == VideoStatus.Ready))
            .Select(c => new { c.Hash, c.NodeId })
            .ToListAsync(cancellationToken);

        var alive = registry.GetAlive().ToDictionary(n => n.NodeId, StringComparer.Ordinal);

        var chunks = rows.GroupBy(r => r.Hash)
            .Select(g =>
            {
                var holders = g.Select(r => r.NodeId).ToHashSet(StringComparer.Ordinal);
                return new Chunk(g.Key, holders, holders.Where(alive.ContainsKey).ToList());
            })
            .ToList();

        // Chunks short of copies but with at least one live copy to copy FROM. The most endangered go first.
        var needing = chunks
            .Where(c => c.LiveHolders.Count > 0 && c.LiveHolders.Count < target)
            .OrderBy(c => c.LiveHolders.Count)
            .ToList();

        var withoutLiveCopy = chunks.Count(c => c.LiveHolders.Count == 0);
        if (withoutLiveCopy > 0)
            logger.LogWarning("{Count} chunk(s) currently have no live copy and cannot be repaired until a holder comes back", withoutLiveCopy);

        if (needing.Count == 0)
            return; // healthy: stay quiet

        // 2. Plan the copies. "Load" starts at each node's chunk count and grows as we assign, so a big repair
        //    is spread over the nodes instead of piling onto the one that was emptiest at the start.
        var load = alive.Values.ToDictionary(n => n.NodeId, n => n.ChunkCount, StringComparer.Ordinal);
        var orders = new List<(string Hash, NodeInfo Source, NodeInfo Target)>();
        var skipped = 0;

        foreach (var chunk in needing)
        {
            if (orders.Count >= settings.RepairBatchSize)
                break;

            var source = alive[chunk.LiveHolders[Random.Shared.Next(chunk.LiveHolders.Count)]];
            var chosen = new HashSet<string>(StringComparer.Ordinal);

            for (var missing = target - chunk.LiveHolders.Count; missing > 0 && orders.Count < settings.RepairBatchSize; missing--)
            {
                // A live node that doesn't already hold it, with the fewest chunks.
                var candidate = alive.Values
                    .Where(n => !chunk.Holders.Contains(n.NodeId) && !chosen.Contains(n.NodeId))
                    .OrderBy(n => load[n.NodeId])
                    .FirstOrDefault();

                if (candidate is null)
                {
                    skipped++; // fewer live nodes than the target: nothing more can be done for this chunk now
                    break;
                }

                chosen.Add(candidate.NodeId);
                load[candidate.NodeId]++;
                orders.Add((chunk.Hash, source, candidate));
            }
        }

        // 3. Carry them out, a few at a time. Results are written to the database afterwards, one by one
        //    (a DbContext is not thread-safe).
        var succeeded = new ConcurrentBag<(string Hash, string NodeId)>();
        var failed = 0;
        await Parallel.ForEachAsync(orders,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, settings.RepairParallelism), CancellationToken = cancellationToken },
            async (order, token) =>
            {
                var ok = await nodes.ReplicateAsync(order.Target.Address, new ReplicateRequest(order.Hash, order.Source.Address), token);
                if (ok)
                    succeeded.Add((order.Hash, order.Target.NodeId));
                else
                    Interlocked.Increment(ref failed);
            });

        foreach (var (hash, nodeId) in succeeded)
            await db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO ChunkLocations (Hash, NodeId) VALUES ({hash}, {nodeId})", cancellationToken);

        logger.LogInformation("repair: {Short} chunks short of copies, {Copied} copied, {Failed} failed, {Skipped} skipped (no node to copy to)",
            needing.Count, succeeded.Count, failed, skipped);
    }
}
