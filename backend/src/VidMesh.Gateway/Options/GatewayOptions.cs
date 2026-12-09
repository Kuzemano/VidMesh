namespace VidMesh.Gateway;

/// <summary>Gateway settings. Bound from the "Gateway" config section (env: Gateway__*).</summary>
public class GatewayOptions
{
    public const string SectionName = "Gateway";

    /// <summary>Where the Coordinator lives (in Docker: http://coordinator:5200).</summary>
    public string CoordinatorUrl { get; set; } = "http://localhost:5200";

    /// <summary>How long to wait for ONE node to deliver a chunk before trying the next copy.</summary>
    public int NodeTimeoutSeconds { get; set; } = 3;

    /// <summary>Memory reserved for verified chunks, so repeat views and seeking don't go back to the nodes.</summary>
    public int ChunkCacheMb { get; set; } = 200;
}
