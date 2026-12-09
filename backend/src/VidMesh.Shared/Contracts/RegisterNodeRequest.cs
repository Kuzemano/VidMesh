namespace VidMesh.Shared;

public record RegisterNodeRequest(
    string NodeId,
    string Address,
    long FreeSpaceMb,
    string[] ChunkHashes);
