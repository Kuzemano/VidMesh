namespace VidMesh.StorageNode;

/// <summary>Settings for one storage node. Bound from the "Node" config section (env: Node__*).</summary>
public class NodeOptions
{
    public const string SectionName = "Node";

    /// <summary>Unique name of this node, e.g. "node-1".</summary>
    public string Id { get; set; } = "node-1";

    /// <summary>Address OTHER services use to reach this node (in Docker: http://node1:6001, never localhost).</summary>
    public string PublicAddress { get; set; } = "http://localhost:6001";

    /// <summary>Root folder where chunks are stored.</summary>
    public string DataPath { get; set; } = "./data/chunks";

    /// <summary>Where heartbeats are sent.</summary>
    public string CoordinatorUrl { get; set; } = "http://localhost:5200";

    public int HeartbeatSeconds { get; set; } = 5;

    /// <summary>Chunks larger than this are rejected (a 4 s segment is roughly 0.5-3 MB).</summary>
    public int MaxChunkMb { get; set; } = 20;

    /// <summary>A save is refused (DiskFull) if it would leave less free space than this.</summary>
    public long MinFreeSpaceMb { get; set; } = 100;

    /// <summary>How often the node re-reads and re-hashes all its chunks to catch silent corruption. 0 turns the scrubber off. Fractions allowed.</summary>
    public double ScrubIntervalMinutes { get; set; } = 10;
}
