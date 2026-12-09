namespace VidMesh.Coordinator;

/// <summary>
/// "This node holds a copy of this chunk." Keyed by hash (not by segment) because chunks are content-addressed:
/// an identical chunk used by two videos is stored once. Deliberately has no foreign key to <see cref="Segment"/>:
/// chunks are uploaded to nodes BEFORE the segment rows exist.
/// </summary>
public class ChunkLocation
{
    public required string Hash { get; set; }

    public required string NodeId { get; set; }
}
