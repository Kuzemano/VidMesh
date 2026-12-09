namespace VidMesh.Coordinator;

/// <summary>
/// Watches the <see cref="NodeRegistry"/> every 5 seconds and logs when a node becomes dead or alive again.
/// Liveness itself doesn't depend on this class (the registry computes it on read); it exists so the Coordinator's
/// log tells the story of a failure ("node-3 is DEAD ... node-3 is ALIVE again") during the demo.
/// Logs changes only, never the same state twice.
/// </summary>
public class NodeMonitor(NodeRegistry registry, TimeProvider clock, ILogger<NodeMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    // Last state we reported per node. Only touched from the monitor's own loop.
    private readonly Dictionary<string, bool> _wasAlive = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    CheckOnce();
                }
                catch (Exception ex)
                {
                    // An unhandled exception in a BackgroundService stops the whole app: never let one escape.
                    logger.LogError(ex, "Node monitor check failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>One pass over all nodes: logs each node whose state changed since the previous pass.</summary>
    public void CheckOnce()
    {
        var now = clock.GetUtcNow().UtcDateTime;

        foreach (var node in registry.GetAll())
        {
            var seenBefore = _wasAlive.TryGetValue(node.NodeId, out var wasAlive);
            _wasAlive[node.NodeId] = node.IsAlive;

            if (!seenBefore)
            {
                if (node.IsAlive)
                    logger.LogInformation("{NodeId} is ALIVE ({Address})", node.NodeId, node.Address);
                else
                    logger.LogWarning("{NodeId} is DEAD (last seen {Seconds}s ago)", node.NodeId, SecondsSince(node.LastSeen, now));
            }
            else if (wasAlive && !node.IsAlive)
            {
                logger.LogWarning("{NodeId} is DEAD (last seen {Seconds}s ago)", node.NodeId, SecondsSince(node.LastSeen, now));
            }
            else if (!wasAlive && node.IsAlive)
            {
                logger.LogInformation("{NodeId} is ALIVE again", node.NodeId);
            }
        }
    }

    private static int SecondsSince(DateTime lastSeen, DateTime now) => (int)(now - lastSeen).TotalSeconds;
}
