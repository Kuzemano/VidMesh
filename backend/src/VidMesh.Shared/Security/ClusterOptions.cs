namespace VidMesh.Shared;

/// <summary>
/// The shared secret every internal service call must carry.
/// Bound from the "Cluster" config section (env var: Cluster__Key).
/// </summary>
public class ClusterOptions
{
    public const string SectionName = "Cluster";

    /// <summary>Name of the HTTP header that carries the key.</summary>
    public const string HeaderName = "X-Cluster-Key";

    public string Key { get; set; } = "";
}
