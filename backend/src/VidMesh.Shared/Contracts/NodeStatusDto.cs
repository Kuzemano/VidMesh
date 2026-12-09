namespace VidMesh.Shared;

public record NodeStatusDto(
    string NodeId,
    string Address,
    bool IsAlive,
    DateTime LastSeen,
    long FreeSpaceMb,
    int ChunkCount);
