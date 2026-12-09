using Microsoft.Extensions.Options;

namespace VidMesh.Coordinator;

/// <summary>
/// Decides which nodes receive each segment of a video. Call <see cref="CreatePlan"/> once per video, then ask the plan
/// for each segment.
/// </summary>
public class PlacementService(NodeRegistry registry, IOptions<CoordinatorOptions> options)
{
    /// <summary>
    /// Takes the nodes that are alive right now, shuffles them ONCE, and returns a plan: segment <c>i</c> goes to the
    /// nodes at positions <c>i, i+1, i+2 (mod n)</c> of that shuffled list.
    /// </summary>
    public PlacementPlan CreatePlan()
    {
        var nodes = registry.GetAlive().ToArray();
        Random.Shared.Shuffle(nodes);
        return new PlacementPlan(nodes, options.Value.ReplicationFactor);
    }
}

/// <summary>The placement of one video: a fixed, shuffled snapshot of the live nodes.</summary>
public sealed class PlacementPlan(NodeInfo[] shuffledNodes, int replicationFactor)
{
    /// <summary>How many nodes can be used (0 = nobody is alive).</summary>
    public int NodeCount => shuffledNodes.Length;

    /// <summary>
    /// The nodes that should hold segment <paramref name="segmentIndex"/>: <c>min(replicationFactor, nodeCount)</c> DIFFERENT
    /// nodes. Consecutive segments start one node further along, which spreads the video evenly over all nodes.
    /// </summary>
    public IReadOnlyList<NodeInfo> NodesFor(int segmentIndex)
    {
        var count = Math.Min(replicationFactor, shuffledNodes.Length);
        var targets = new NodeInfo[count];
        for (var copy = 0; copy < count; copy++)
            targets[copy] = shuffledNodes[(segmentIndex + copy) % shuffledNodes.Length];
        return targets;
    }
}
