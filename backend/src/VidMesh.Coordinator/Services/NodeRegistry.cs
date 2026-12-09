using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>What the Coordinator knows about one storage node. Immutable: an update replaces the whole record.</summary>
public sealed record NodeInfo(string NodeId, string Address, long FreeSpaceMb, int ChunkCount, DateTime LastSeen);

/// <summary>
/// The Coordinator's live picture of the cluster: which nodes exist and when each was last heard from.
/// Lives in memory only (singleton). Liveness changes every few seconds, so persisting it would be pointless
/// database churn; after a Coordinator restart it is rebuilt within one heartbeat interval, because nodes whose
/// heartbeat gets a 404 register again.
/// </summary>
public class NodeRegistry(IOptions<CoordinatorOptions> options, TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, NodeInfo> _nodes = new();
    private readonly TimeSpan _deadAfter = TimeSpan.FromSeconds(options.Value.NodeDeadAfterSeconds);

    /// <summary>Adds the node, or replaces what we knew about it. Counts as "heard from just now".</summary>
    public void Register(RegisterNodeRequest request)
    {
        _nodes[request.NodeId] = new NodeInfo(
            request.NodeId, request.Address, request.FreeSpaceMb, request.ChunkHashes.Length, Now());
    }

    /// <summary>
    /// Records a heartbeat. Returns false if the node is unknown (the Coordinator restarted), which the node
    /// answers by registering again.
    /// </summary>
    public bool Heartbeat(HeartBeatRequest request)
    {
        if (!_nodes.ContainsKey(request.NodeId))
            return false;

        // LastSeen is OUR clock at the moment we received it, never the node's SentAt:
        // different machines' clocks disagree, and a node with a wrong clock must not look dead (or immortal).
        _nodes[request.NodeId] = new NodeInfo(
            request.NodeId, request.Address, request.FreeSpaceMb, request.ChunkCount, Now());
        return true;
    }

    /// <summary>True if the node is known and was heard from less than NodeDeadAfterSeconds ago.</summary>
    public bool IsAlive(string nodeId)
        => _nodes.TryGetValue(nodeId, out var node) && IsAlive(node, Now());

    /// <summary>The node's address whether it is alive or not (null if unknown).</summary>
    public string? GetAddress(string nodeId)
        => _nodes.TryGetValue(nodeId, out var node) ? node.Address : null;

    /// <summary>Only the nodes that are alive right now, ordered by id.</summary>
    public IReadOnlyList<NodeInfo> GetAlive()
    {
        var now = Now();
        return _nodes.Values.Where(n => IsAlive(n, now)).OrderBy(n => n.NodeId, StringComparer.Ordinal).ToList();
    }

    /// <summary>Every node ever registered, alive or dead, ordered by id. Used by GET /nodes and the monitor.</summary>
    public IReadOnlyList<NodeStatusDto> GetAll()
    {
        var now = Now();
        return _nodes.Values
            .OrderBy(n => n.NodeId, StringComparer.Ordinal)
            .Select(n => new NodeStatusDto(n.NodeId, n.Address, IsAlive(n, now), n.LastSeen, n.FreeSpaceMb, n.ChunkCount))
            .ToList();
    }

    // Computed on read, so there is no "mark dead" step that could be forgotten or run late.
    private bool IsAlive(NodeInfo node, DateTime now) => now - node.LastSeen < _deadAfter;

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
}
