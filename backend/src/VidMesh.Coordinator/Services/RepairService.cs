using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>What one repair pass found and did.</summary>
public sealed record RepairSummary(int UnderReplicated, int Repaired, int Failed, int Skipped, int WithoutLiveCopy)
{
    public bool IsQuiet => UnderReplicated == 0 && WithoutLiveCopy == 0;
}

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
    private int _lastReportedLost;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.RepairIntervalSeconds)));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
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

    /// <summary>One repair pass. Public so it can also be run on demand.</summary>
    public async Task<RepairSummary> RunOnceAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var target = settings.ReplicationFactor;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CoordinatorDb>();
        var nodes = scope.ServiceProvider.GetRequiredService<NodeClient>();

        // 1. Where does every chunk stand?
        var analysis = await ReplicationAnalyzer.AnalyzeAsync(db, registry, cancellationToken);
        var alive = registry.GetAlive().ToDictionary(n => n.NodeId, StringComparer.Ordinal);

        // Chunks that are short of copies but still have at least one live copy to copy FROM. The most endangered go first.
        var needing = analysis.Chunks
            .Where(c => c.LiveHolders.Count > 0 && c.LiveHolders.Count < target)
            .OrderBy(c => c.LiveHolders.Count)
            .ToList();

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
                // Live nodes that don't already hold it (a dead holder's stale row also excludes it: it can't be used anyway).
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

        // 3. Carry them out, a few at a time. Results are collected and written to the database afterwards, sequentially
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

        var summary = new RepairSummary(needing.Count, succeeded.Count, failed, skipped, analysis.WithoutLiveCopy);
        Report(summary);
        return summary;
    }

    private void Report(RepairSummary summary)
    {
        if (summary.UnderReplicated > 0)
        {
            logger.LogInformation("repair: {UnderReplicated} chunks short of copies, {Repaired} copied, {Failed} failed, {Skipped} skipped (no node to copy to)",
                summary.UnderReplicated, summary.Repaired, summary.Failed, summary.Skipped);
        }

        // Chunks with no live copy can't be repaired now; they may come back when a node does. Say so only when it changes.
        if (summary.WithoutLiveCopy != _lastReportedLost)
        {
            if (summary.WithoutLiveCopy > 0)
                logger.LogWarning("{Count} chunk(s) currently have no live copy and cannot be repaired until a holder comes back", summary.WithoutLiveCopy);
            else
                logger.LogInformation("every chunk has at least one live copy again");
            _lastReportedLost = summary.WithoutLiveCopy;
        }
    }
}
