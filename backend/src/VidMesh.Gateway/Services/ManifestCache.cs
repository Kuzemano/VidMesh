using System.Collections.Concurrent;
using VidMesh.Shared;

namespace VidMesh.Gateway;

/// <summary>
/// Remembers video manifests. A manifest of a Ready video NEVER changes, so it is cached forever (a few KB each):
/// opening a video again costs nothing, and a video that was already opened keeps working if the Coordinator goes down.
/// Only successful lookups are cached; "not found", "not ready" and "Coordinator down" are asked again next time.
/// </summary>
public class ManifestCache(CoordinatorClient coordinator)
{
    private readonly ConcurrentDictionary<string, ManifestDto> _manifests = new();

    public async Task<ManifestResult> GetAsync(string videoId, CancellationToken cancellationToken)
    {
        if (_manifests.TryGetValue(videoId, out var cached))
            return new ManifestResult(LookupStatus.Ok, cached);

        var result = await coordinator.GetManifestAsync(videoId, cancellationToken);
        if (result is { Status: LookupStatus.Ok, Manifest: not null })
            _manifests[videoId] = result.Manifest;

        return result;
    }
}
