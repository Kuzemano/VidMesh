using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.StorageNode;

/// <summary>
/// Catches silent corruption (a bit flipped on the disk, a damaged file) before a viewer ever hits it.
/// Every <c>ScrubIntervalMinutes</c> it re-reads every chunk, recomputes the SHA-256 and compares it with the file's name.
/// A chunk that no longer matches is deleted and reported to the Coordinator, which removes the copy from its records
/// and orders a fresh one (the repair loop).
/// </summary>
public class DiskScrubber(
    ChunkStore store,
    CoordinatorClient coordinator,
    IOptions<NodeOptions> options,
    ILogger<DiskScrubber> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var minutes = options.Value.ScrubIntervalMinutes;
        if (minutes <= 0)
        {
            logger.LogInformation("Disk scrubber is turned off (Node:ScrubIntervalMinutes = 0)");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(minutes));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ScrubOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // An unhandled exception in a BackgroundService stops the whole node.
                    logger.LogError(ex, "Disk scrub failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>One full pass over the disk. Returns how many chunks were found corrupt (and removed).</summary>
    public async Task<int> ScrubOnceAsync(CancellationToken cancellationToken)
    {
        var checkedCount = 0;
        var corrupt = 0;

        foreach (var hash in store.ListAll())
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? actual;
            try
            {
                await using var stream = store.OpenRead(hash) ?? throw new FileNotFoundException(); // vanished since the listing
                actual = await ChunkHash.ComputeAsync(stream, cancellationToken);
            }
            catch (FileNotFoundException)
            {
                continue; // deleted meanwhile (for example by a report): nothing to check
            }
            catch (IOException ex)
            {
                logger.LogWarning("Could not read chunk {Hash} during the disk scrub: {Reason}", hash, ex.Message);
                continue;
            }

            checkedCount++;
            if (actual == hash)
                continue;

            corrupt++;
            logger.LogWarning("Disk scrub: chunk {Hash} is CORRUPT on disk (its content hashes to {Actual}). Deleting it and reporting", hash, actual);
            store.Delete(hash);
            await coordinator.ReportBadChunkAsync(hash, options.Value.Id, "hash mismatch (disk scrub)", cancellationToken);

            await Task.Yield(); // be gentle: let other work run between files
        }

        if (corrupt > 0)
            logger.LogWarning("Disk scrub finished: {Checked} chunks checked, {Corrupt} corrupt and removed", checkedCount, corrupt);
        else
            logger.LogInformation("Disk scrub finished: {Checked} chunks checked, all intact", checkedCount);

        return corrupt;
    }
}
