namespace VidMesh.Shared;

/// <summary>How well the stored video data is protected right now. "In use" = needed by a finished (Ready) video.</summary>
public record ChunkStatsDto(
    int ChunksInUse,
    int FullyReplicated,
    int UnderReplicated,
    int WithoutLiveCopy,
    int ReplicationFactor,
    int LiveNodes);
