using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace VidMesh.Shared;

public static class ClusterKeyExtensions
{
    /// <summary>
    /// Requires the X-Cluster-Key header. Works on a single endpoint or a whole MapGroup.
    /// </summary>
    public static TBuilder RequireClusterKey<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.AddEndpointFilter<TBuilder, ClusterKeyFilter>();
}
