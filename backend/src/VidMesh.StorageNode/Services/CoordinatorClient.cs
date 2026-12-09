using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.StorageNode;

/// <summary>
/// The node's side of protocol P2: tells the Coordinator "I exist" (register) and "I'm still alive" (heartbeat).
/// Never throws because the Coordinator is down or slow: that is a normal situation the caller retries.
/// The only exception it lets through is the caller's own cancellation (app shutdown).
/// </summary>
public class CoordinatorClient(HttpClient http, ILogger<CoordinatorClient> logger)
{
    /// <summary>Registers this node, sending the full list of chunks it holds. True if the Coordinator accepted it.</summary>
    public async Task<bool> RegisterAsync(RegisterNodeRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await http.PostAsJsonAsync("/nodes/register", request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return true;

            logger.LogWarning("Register rejected by Coordinator: HTTP {Status}{Hint}", (int)response.StatusCode, Hint(response.StatusCode));
            return false;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Register failed, Coordinator unreachable: {Reason}", ex.Message);
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Register failed, Coordinator did not answer in time");
            return false;
        }
    }

    /// <summary>Sends a heartbeat. <see cref="HeartbeatResult.UnknownNode"/> means: register again.</summary>
    public async Task<HeartbeatResult> HeartbeatAsync(HeartBeatRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await http.PostAsJsonAsync("/nodes/heartbeat", request, cancellationToken);

            if (response.IsSuccessStatusCode)
                return HeartbeatResult.Ok;

            if (response.StatusCode == HttpStatusCode.NotFound)
                return HeartbeatResult.UnknownNode;

            logger.LogWarning("Heartbeat rejected by Coordinator: HTTP {Status}{Hint}", (int)response.StatusCode, Hint(response.StatusCode));
            return HeartbeatResult.Failed;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Heartbeat failed, Coordinator unreachable: {Reason}", ex.Message);
            return HeartbeatResult.Failed;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Heartbeat failed, Coordinator did not answer in time");
            return HeartbeatResult.Failed;
        }
    }

    /// <summary>Tells the Coordinator that a copy held by <paramref name="nodeId"/> is bad. Best effort: never throws.</summary>
    public async Task ReportBadChunkAsync(string hash, string nodeId, string reason, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await http.PostAsJsonAsync($"/chunks/{hash}/report", new ReportChunkRequest(nodeId, reason), cancellationToken);
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("Coordinator refused the report about chunk {Hash}: HTTP {Status}{Hint}", hash, (int)response.StatusCode, Hint(response.StatusCode));
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Could not report corrupt chunk {Hash}, Coordinator unreachable: {Reason}", hash, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Could not report corrupt chunk {Hash}: the Coordinator did not answer in time", hash);
        }
    }

    // A 401 almost always means the two services were started with different Cluster:Key values.
    private static string Hint(HttpStatusCode status)
        => status == HttpStatusCode.Unauthorized ? " (check that Cluster:Key matches the Coordinator's)" : "";
}

public static class CoordinatorClientExtensions
{
    /// <summary>Registers <see cref="CoordinatorClient"/> with the Coordinator's address, a 5 s timeout and the cluster-key handler.</summary>
    public static IServiceCollection AddCoordinatorClient(this IServiceCollection services)
    {
        services.AddHttpClient<CoordinatorClient>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<NodeOptions>>().Value;
                client.BaseAddress = new Uri(options.CoordinatorUrl);
                client.Timeout = TimeSpan.FromSeconds(5);
            })
            .AddHttpMessageHandler<ClusterKeyHandler>();

        return services;
    }
}
