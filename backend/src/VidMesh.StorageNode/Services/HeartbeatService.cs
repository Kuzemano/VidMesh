using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.StorageNode;

/// <summary>
/// Keeps the Coordinator informed that this node exists and is alive (protocol P2).
///
///   register (retry every 3 s until it works)  ->  heartbeat every N seconds  ->  on "unknown node": register again
///
/// Runs for the whole life of the node. No failure here may crash the node: a node that can't reach the
/// Coordinator must keep serving chunks, and simply keep trying.
/// </summary>
public class HeartbeatService(
    CoordinatorClient coordinator,
    ChunkStore store,
    IOptions<NodeOptions> options,
    ILogger<HeartbeatService> logger) : BackgroundService
{
    private static readonly TimeSpan RegisterRetryDelay = TimeSpan.FromSeconds(3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The code before the first await runs synchronously during host startup. Yield so the
        // (disk-scanning) registration never delays the node from starting to listen.
        await Task.Yield();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RegisterUntilAcceptedAsync(stoppingToken);
                await SendHeartbeatsUntilForgottenAsync(stoppingToken);
                // Only reached when the Coordinator forgot us: loop around and register again.
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>Retries every 3 s, forever, until the Coordinator accepts the registration.</summary>
    private async Task RegisterUntilAcceptedAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                // Rebuilt on every attempt, so a late success reports the chunks held *now*.
                var request = BuildRegisterRequest();
                if (await coordinator.RegisterAsync(request, ct))
                {
                    logger.LogInformation("Registered with the Coordinator as {NodeId} ({Count} chunks, {FreeMb} MB free)",
                        request.NodeId, request.ChunkHashes.Length, request.FreeSpaceMb);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // e.g. the disk could not be read. Must not kill the loop (an unhandled exception here stops the whole app).
                logger.LogError(ex, "Registration attempt failed unexpectedly");
            }

            await Task.Delay(RegisterRetryDelay, ct);
        }
    }

    /// <summary>Returns when the Coordinator reports it doesn't know this node (it restarted). Throws only on shutdown.</summary>
    private async Task SendHeartbeatsUntilForgottenAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.HeartbeatSeconds));
        using var timer = new PeriodicTimer(interval);
        var failing = false;

        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                switch (await coordinator.HeartbeatAsync(BuildHeartbeat(), ct))
                {
                    case HeartbeatResult.Ok:
                        if (failing)
                            logger.LogInformation("Heartbeats are reaching the Coordinator again");
                        failing = false;
                        break;

                    case HeartbeatResult.UnknownNode:
                        logger.LogWarning("The Coordinator does not know this node (it probably restarted). Registering again");
                        return;

                    case HeartbeatResult.Failed:
                        failing = true; // the client already logged why
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Heartbeat failed unexpectedly");
            }
        }
    }

    private RegisterNodeRequest BuildRegisterRequest()
    {
        var node = options.Value;
        return new RegisterNodeRequest(node.Id, node.PublicAddress, store.FreeSpaceMb(), store.ListAll().ToArray());
    }

    private HeartBeatRequest BuildHeartbeat()
    {
        var node = options.Value;
        return new HeartBeatRequest(node.Id, node.PublicAddress, store.FreeSpaceMb(), store.Count, DateTime.UtcNow);
    }
}
