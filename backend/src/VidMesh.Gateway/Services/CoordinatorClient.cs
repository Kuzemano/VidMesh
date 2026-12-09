using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.Gateway;

public enum LookupStatus
{
    Ok,
    NotFound,
    /// <summary>The video exists but isn't Ready yet (Coordinator answered 409).</summary>
    NotReady,
    /// <summary>The Coordinator could not be reached or answered with an error.</summary>
    Unavailable
}

public sealed record ManifestResult(LookupStatus Status, ManifestDto? Manifest = null);

public sealed record LocationsResult(LookupStatus Status, IReadOnlyList<ChunkLocationDto>? Locations = null);

/// <summary>
/// The Gateway's questions to the Coordinator (protocol P4): what is in this video, who holds this chunk, and
/// "this copy is bad". Never throws because the Coordinator is down: that becomes <see cref="LookupStatus.Unavailable"/>.
/// </summary>
public class CoordinatorClient(HttpClient http, ILogger<CoordinatorClient> logger)
{
    public async Task<ManifestResult> GetManifestAsync(string videoId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync($"/videos/{Uri.EscapeDataString(videoId)}/manifest", cancellationToken);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    var manifest = await response.Content.ReadFromJsonAsync<ManifestDto>(cancellationToken);
                    return manifest is null ? new ManifestResult(LookupStatus.Unavailable) : new ManifestResult(LookupStatus.Ok, manifest);
                case HttpStatusCode.NotFound:
                    return new ManifestResult(LookupStatus.NotFound);
                case HttpStatusCode.Conflict:
                    return new ManifestResult(LookupStatus.NotReady);
                default:
                    logger.LogWarning("Coordinator answered HTTP {Status} for the manifest of {VideoId}{Hint}", (int)response.StatusCode, videoId, Hint(response.StatusCode));
                    return new ManifestResult(LookupStatus.Unavailable);
            }
        }
        catch (Exception ex) when (IsConnectionProblem(ex, cancellationToken))
        {
            logger.LogWarning("Coordinator unreachable while fetching the manifest of {VideoId}: {Reason}", videoId, ex.Message);
            return new ManifestResult(LookupStatus.Unavailable);
        }
    }

    public async Task<LocationsResult> GetLocationsAsync(string hash, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync($"/chunks/{hash}/locations", cancellationToken);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    var locations = await response.Content.ReadFromJsonAsync<List<ChunkLocationDto>>(cancellationToken);
                    return locations is null ? new LocationsResult(LookupStatus.Unavailable) : new LocationsResult(LookupStatus.Ok, locations);
                case HttpStatusCode.NotFound:
                    return new LocationsResult(LookupStatus.NotFound);
                default:
                    logger.LogWarning("Coordinator answered HTTP {Status} for the locations of {Hash}{Hint}", (int)response.StatusCode, hash, Hint(response.StatusCode));
                    return new LocationsResult(LookupStatus.Unavailable);
            }
        }
        catch (Exception ex) when (IsConnectionProblem(ex, cancellationToken))
        {
            logger.LogWarning("Coordinator unreachable while looking up chunk {Hash}: {Reason}", hash, ex.Message);
            return new LocationsResult(LookupStatus.Unavailable);
        }
    }

    /// <summary>Tells the Coordinator a copy is bad. Best effort: never throws, and uses no cancellation token so it survives the end of the request that triggered it.</summary>
    public async Task ReportAsync(string hash, string nodeId, string reason)
    {
        try
        {
            using var response = await http.PostAsJsonAsync($"/chunks/{hash}/report", new ReportChunkRequest(nodeId, reason));
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("Coordinator refused the report about {Hash} on {NodeId}: HTTP {Status}", hash, nodeId, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning("Could not report {Hash} on {NodeId} to the Coordinator: {Reason}", hash, nodeId, ex.Message);
        }
    }

    // Our own caller cancelling (the player went away) is not a Coordinator problem and must keep propagating.
    private static bool IsConnectionProblem(Exception ex, CancellationToken caller)
        => ex is HttpRequestException || (ex is OperationCanceledException && !caller.IsCancellationRequested);

    private static string Hint(HttpStatusCode status)
        => status == HttpStatusCode.Unauthorized ? " (check that Cluster:Key matches the Coordinator's)" : "";
}

public static class CoordinatorClientExtensions
{
    /// <summary>
    /// Registers the client used by long-lived singletons. Connections are recycled every 2 minutes so a singleton holding
    /// this client still notices DNS changes (a restarted Coordinator container gets a new address).
    /// </summary>
    public static IServiceCollection AddCoordinatorClient(this IServiceCollection services)
    {
        services.AddHttpClient<CoordinatorClient>((provider, client) =>
            {
                client.BaseAddress = new Uri(provider.GetRequiredService<IOptions<GatewayOptions>>().Value.CoordinatorUrl);
                client.Timeout = TimeSpan.FromSeconds(5);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
            .AddHttpMessageHandler<ClusterKeyHandler>();

        // Used by ChunkFetcher to talk to storage nodes (their addresses differ per request, so no base address).
        services.AddHttpClient("nodes", (provider, client) =>
                client.Timeout = TimeSpan.FromSeconds(Math.Max(1, provider.GetRequiredService<IOptions<GatewayOptions>>().Value.NodeTimeoutSeconds)))
            .AddHttpMessageHandler<ClusterKeyHandler>();

        return services;
    }
}
