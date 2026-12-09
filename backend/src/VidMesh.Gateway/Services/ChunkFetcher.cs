using VidMesh.Shared;

namespace VidMesh.Gateway;

public enum FetchStatus { Ok, NotFound, Unavailable }

public sealed record FetchResult(FetchStatus Status, byte[]? Bytes = null, string? ServedBy = null, string? Error = null);

/// <summary>
/// Gets one chunk for a player: cache, else ask the Coordinator who holds it, try the copies in turn, and hand out
/// only bytes whose SHA-256 matches the chunk's name. A dead or lying node costs the player nothing as long as one good
/// copy exists. Register as a singleton.
/// </summary>
public class ChunkFetcher(
    CoordinatorClient coordinator,
    ChunkCache cache,
    IHttpClientFactory httpClients,
    ILogger<ChunkFetcher> logger)
{
    public async Task<FetchResult> FetchAsync(string hash, CancellationToken cancellationToken)
    {
        // 1. Already verified and in memory?
        if (cache.TryGet(hash, out var cached))
            return new FetchResult(FetchStatus.Ok, cached, "cache");

        // 2. Who holds it? (live nodes only)
        var lookup = await coordinator.GetLocationsAsync(hash, cancellationToken);
        if (lookup.Status == LookupStatus.NotFound)
            return new FetchResult(FetchStatus.NotFound, Error: "chunk not found");
        if (lookup.Status != LookupStatus.Ok)
            return new FetchResult(FetchStatus.Unavailable, Error: "coordinator unavailable");
        if (lookup.Locations!.Count == 0)
            return new FetchResult(FetchStatus.Unavailable, Error: "no live copy of this chunk");

        // 3. Try the copies in random order, which spreads the load over the replicas.
        var order = lookup.Locations.ToArray();
        Random.Shared.Shuffle(order);

        var http = httpClients.CreateClient("nodes");
        foreach (var location in order)
        {
            try
            {
                using var response = await http.GetAsync($"{location.Address.TrimEnd('/')}/chunks/{hash}", cancellationToken);

                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    logger.LogWarning("{NodeId} does not have chunk {Hash} although it should", location.NodeId, hash);
                    ReportInBackground(hash, location.NodeId, "missing");
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning("{NodeId} answered HTTP {Status} for chunk {Hash}", location.NodeId, (int)response.StatusCode, hash);
                    continue;
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);

                // Never trust a node: check the bytes really are what the name promises.
                if (!ChunkHash.Matches(bytes, hash))
                {
                    logger.LogWarning("{NodeId} returned corrupt data for chunk {Hash}", location.NodeId, hash);
                    ReportInBackground(hash, location.NodeId, "hash mismatch");
                    continue;
                }

                cache.Set(hash, bytes);
                return new FetchResult(FetchStatus.Ok, bytes, location.NodeId);
            }
            catch (HttpRequestException ex)
            {
                // Dead node. The Coordinator learns about dead nodes from missing heartbeats, so this is not
                // reported: the next copy is simply tried.
                logger.LogWarning("{NodeId} unreachable for chunk {Hash}: {Reason}", location.NodeId, hash, ex.Message);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("{NodeId} did not deliver chunk {Hash} in time", location.NodeId, hash);
            }
        }

        return new FetchResult(FetchStatus.Unavailable, Error: "no node could deliver a valid copy of this chunk");
    }

    // Fire and forget: the player must not wait for this. The client swallows its own errors.
    private void ReportInBackground(string hash, string nodeId, string reason) => _ = coordinator.ReportAsync(hash, nodeId, reason);
}
