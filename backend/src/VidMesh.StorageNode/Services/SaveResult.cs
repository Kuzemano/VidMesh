namespace VidMesh.StorageNode;

/// <summary>Outcome of <see cref="ChunkStore.SaveAsync"/>. The endpoint maps each to an HTTP status.</summary>
public enum SaveResult
{
    /// <summary>Newly stored (HTTP 201).</summary>
    Created,

    /// <summary>Already on disk, nothing written (HTTP 200). Makes PUT safe to repeat.</summary>
    AlreadyExists,

    /// <summary>The bytes do not hash to the claimed name; nothing was written (HTTP 422).</summary>
    HashMismatch,

    /// <summary>Not enough free disk space; nothing was written (HTTP 507).</summary>
    DiskFull
}
