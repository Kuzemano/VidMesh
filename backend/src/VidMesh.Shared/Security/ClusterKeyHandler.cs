using Microsoft.Extensions.Options;

namespace VidMesh.Shared;

/// <summary>
/// DelegatingHandler (sending side): stamps X-Cluster-Key on every outgoing request.
/// Attach with <c>.AddHttpMessageHandler&lt;ClusterKeyHandler&gt;()</c>; register it as transient.
/// </summary>
public class ClusterKeyHandler(IOptions<ClusterOptions> options) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove(ClusterOptions.HeaderName);
        request.Headers.TryAddWithoutValidation(ClusterOptions.HeaderName, options.Value.Key);
        return base.SendAsync(request, cancellationToken);
    }
}
