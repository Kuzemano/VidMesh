using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>
/// The Coordinator's side of its conversations with storage nodes (protocols P3 and P6): store a chunk, delete a chunk,
/// order a copy. A node being down, slow or refusing is NORMAL in this system, so these methods never throw for that:
/// they return false and log why. Only the caller's own cancellation (app shutdown) is allowed through.
/// The X-Cluster-Key header is added automatically by the handler registered with this client.
/// </summary>
public class NodeClient(HttpClient http, ILogger<NodeClient> logger)
{
    /// <summary>Stores a chunk on a node. True if the node now holds it (201 stored, or 200 already had it).</summary>
    public async Task<bool> PutChunkAsync(string nodeAddress, string hash, byte[] bytes, CancellationToken cancellationToken = default)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        return await SendAsync(HttpMethod.Put, $"{nodeAddress.TrimEnd('/')}/chunks/{hash}", content, "store chunk", cancellationToken);
    }

    /// <summary>Deletes a chunk from a node. True if the node confirmed (204). Deleting a missing chunk also counts as success.</summary>
    public Task<bool> DeleteChunkAsync(string nodeAddress, string hash, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Delete, $"{nodeAddress.TrimEnd('/')}/chunks/{hash}", null, "delete chunk", cancellationToken);

    /// <summary>Orders a node to fetch a chunk from another node and store it (repair). True if the node reports it now holds it.</summary>
    public async Task<bool> ReplicateAsync(string nodeAddress, ReplicateRequest request, CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(request);
        return await SendAsync(HttpMethod.Post, $"{nodeAddress.TrimEnd('/')}/replicate", content, "replicate chunk", cancellationToken);
    }

    private async Task<bool> SendAsync(HttpMethod method, string url, HttpContent? content, string what, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, url) { Content = content };
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
                return true;

            logger.LogWarning("Node refused to {What} ({Url}): HTTP {Status}{Hint}", what, url, (int)response.StatusCode,
                response.StatusCode == HttpStatusCode.Unauthorized ? " (check that Cluster:Key matches the node's)" : "");
            return false;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Could not {What} ({Url}): {Reason}", what, url, ex.Message);
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Could not {What} ({Url}): the node did not answer in time", what, url);
            return false;
        }
    }
}

public static class NodeClientExtensions
{
    /// <summary>Registers <see cref="NodeClient"/> with a 10 s timeout and the cluster-key handler.</summary>
    public static IServiceCollection AddNodeClient(this IServiceCollection services)
    {
        services.AddHttpClient<NodeClient>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .AddHttpMessageHandler<ClusterKeyHandler>();
        return services;
    }
}
