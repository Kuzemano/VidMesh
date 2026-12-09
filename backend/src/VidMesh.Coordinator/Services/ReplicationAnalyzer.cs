using Microsoft.EntityFrameworkCore;
using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>How well one chunk is stored: who holds it, and how many of those holders are alive.</summary>
public sealed record ChunkHealth(string Hash, IReadOnlySet<string> Holders, IReadOnlyList<string> LiveHolders);

/// <summary>A snapshot of the whole cluster's redundancy.</summary>
public sealed record ReplicationAnalysis(int ChunksInUse, IReadOnlyList<ChunkHealth> Chunks, int WithoutLiveCopy);

public static class ReplicationAnalyzer
{
    /// <summary>
    /// Looks at every chunk that a READY video needs (chunks of failed or unfinished uploads are ignored) and works out
    /// how many live copies each has. A chunk with no live copy is counted in <see cref="ReplicationAnalysis.WithoutLiveCopy"/>:
    /// that includes chunks whose every holder is dead right now, and chunks with no location row at all.
    /// </summary>
    public static async Task<ReplicationAnalysis> AnalyzeAsync(CoordinatorDb db, NodeRegistry registry, CancellationToken cancellationToken)
    {
        var inUse = await db.Segments.AsNoTracking()
            .Where(s => s.Video!.Status == VideoStatus.Ready)
            .Select(s => s.Hash).Distinct()
            .ToListAsync(cancellationToken);

        var rows = await db.ChunkLocations.AsNoTracking()
            .Where(c => db.Segments.Any(s => s.Hash == c.Hash && s.Video!.Status == VideoStatus.Ready))
            .Select(c => new { c.Hash, c.NodeId })
            .ToListAsync(cancellationToken);

        var alive = registry.GetAlive().Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);

        var chunks = rows.GroupBy(r => r.Hash)
            .Select(g =>
            {
                var holders = g.Select(r => r.NodeId).ToHashSet(StringComparer.Ordinal);
                return new ChunkHealth(g.Key, holders, holders.Where(alive.Contains).OrderBy(x => x, StringComparer.Ordinal).ToList());
            })
            .ToList();

        var withRows = chunks.Select(c => c.Hash).ToHashSet(StringComparer.Ordinal);
        var withoutLive = inUse.Count(h => !withRows.Contains(h)) + chunks.Count(c => c.LiveHolders.Count == 0);

        return new ReplicationAnalysis(inUse.Count, chunks, withoutLive);
    }
}
