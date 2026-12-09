using System.Collections.Concurrent;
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
    TimeProvider clock,
    ILogger<ChunkFetcher> logger)
{
    private static readonly TimeSpan SuspectFor = TimeSpan.FromSeconds(15);
    private const int MaxRememberedChunks = 50_000;

    // Nodes that just failed to answer: tried last for a while, so a dead node doesn't add a timeout to every chunk.
    private readonly ConcurrentDictionary<string, DateTime> _suspectUntil = new();

    // Last answer the Coordinator gave for each chunk: lets playback continue if the Coordinator goes down.
    private readonly ConcurrentDictionary<string, IReadOnlyList<ChunkLocationDto>> _lastKnownLocations = new();

    public async Task<FetchResult> FetchAsync(string hash, CancellationToken cancellationToken)
    {
        // 1. Already verified and in memory?
        if (cache.TryGet(hash, out var cached))
            return new FetchResult(FetchStatus.Ok, cached, "cache");

        // 2. Who holds it?
        var lookup = await coordinator.GetLocationsAsync(hash, cancellationToken);
        IReadOnlyList<ChunkLocationDto> locations;
        switch (lookup.Status)
        {
            case LookupStatus.Ok:
                locations = lookup.Locations!;
                if (_lastKnownLocations.Count >= MaxRememberedChunks)
                    _lastKnownLocations.Clear();
                _lastKnownLocations[hash] = locations;
                break;
            case LookupStatus.NotFound:
                return new FetchResult(FetchStatus.NotFound, Error: "chunk not found");
            default:
                // Coordinator down: fall back to the last answer, if we ever had one.
                if (!_lastKnownLocations.TryGetValue(hash, out var remembered))
                    return new FetchResult(FetchStatus.Unavailable, Error: "coordinator unavailable");
                logger.LogWarning("Coordinator unavailable: using the last known locations of {Hash}", hash);
                locations = remembered;
                break;
        }

        if (locations.Count == 0)
            return new FetchResult(FetchStatus.Unavailable, Error: "no live copy of this chunk");

        // 3. Try the copies. Shuffled to spread the load over the replicas; nodes that recently failed go last.
        var now = clock.GetUtcNow().UtcDateTime;
        var order = locations.ToArray();
        Random.Shared.Shuffle(order);
        order = order.OrderBy(l => _suspectUntil.TryGetValue(l.NodeId, out var until) && until > now ? 1 : 0).ToArray();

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
                    MarkSuspect(location.NodeId);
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

                _suspectUntil.TryRemove(location.NodeId, out _);
                cache.Set(hash, bytes);
                return new FetchResult(FetchStatus.Ok, bytes, location.NodeId);
            }
            catch (HttpRequestException ex)
            {
                // Dead node: connection refused / unreachable. The Coordinator learns about dead nodes from missing
                // heartbeats, so this is not reported; the next copy is simply tried.
                logger.LogWarning("{NodeId} unreachable for chunk {Hash}: {Reason}", location.NodeId, hash, ex.Message);
                MarkSuspect(location.NodeId);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("{NodeId} did not deliver chunk {Hash} in time", location.NodeId, hash);
                MarkSuspect(location.NodeId);
            }
        }

        return new FetchResult(FetchStatus.Unavailable, Error: "no node could deliver a valid copy of this chunk");
    }

    private readonly ConcurrentDictionary<string, bool> _warmedVideos = new();

    /// <summary>
    /// Called when a video's playlist is served for the first time: looks up where EVERY chunk of the video lives and
    /// remembers it, in the background. A video that has been opened can then be played to the end even if the
    /// Coordinator goes down (the manifest is cached, the locations are remembered, the nodes serve the bytes).
    /// </summary>
    public void WarmUpInBackground(string videoId, IEnumerable<string> chunkHashes)
    {
        if (!_warmedVideos.TryAdd(videoId, true))
            return; // already done for this video

        _ = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(chunkHashes.Where(h => !_lastKnownLocations.ContainsKey(h)).ToList(),
                    new ParallelOptions { MaxDegreeOfParallelism = 4 },
                    async (hash, token) =>
                    {
                        var lookup = await coordinator.GetLocationsAsync(hash, token);
                        if (lookup.Status == LookupStatus.Ok)
                            _lastKnownLocations[hash] = lookup.Locations!;
                    });
            }
            catch (Exception ex)
            {
                logger.LogWarning("Could not remember chunk locations for video {VideoId}: {Reason}", videoId, ex.Message);
                _warmedVideos.TryRemove(videoId, out _); // try again next time the playlist is requested
            }
        });
    }

    private void MarkSuspect(string nodeId) => _suspectUntil[nodeId] = clock.GetUtcNow().UtcDateTime + SuspectFor;

    // Fire and forget: the player must not wait for this. The client swallows its own errors.
    private void ReportInBackground(string hash, string nodeId, string reason) => _ = coordinator.ReportAsync(hash, nodeId, reason);
}
