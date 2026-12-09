namespace VidMesh.StorageNode;

/// <summary>Outcome of a heartbeat. <see cref="UnknownNode"/> tells the caller to register again.</summary>
public enum HeartbeatResult
{
    /// <summary>The Coordinator accepted the heartbeat (HTTP 200).</summary>
    Ok,

    /// <summary>The Coordinator doesn't know this node (HTTP 404): it restarted and lost its registry. Register again.</summary>
    UnknownNode,

    /// <summary>Anything else: Coordinator unreachable, timeout, rejected key, server error.</summary>
    Failed
}
