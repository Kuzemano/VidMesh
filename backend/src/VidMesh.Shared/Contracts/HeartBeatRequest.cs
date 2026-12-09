namespace VidMesh.Shared;

public record HeartBeatRequest(
    string NodeId,
    string Address,
    long FreeSpaceMb,
    int ChunkCount,
    DateTime SentAt);
