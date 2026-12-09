using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>
/// Turns an uploaded video into a stored, playable one. Takes video ids from the <see cref="ProcessingQueue"/>
/// one at a time and, for each:
///   cut into segments (ffmpeg) -> hash each segment -> send it to its nodes -> record where it went ->
///   only when EVERY segment has enough copies, publish the segments and mark the video Ready (in one transaction).
/// Anything that goes wrong marks the video Failed with a readable reason. The temporary files are always removed.
/// </summary>
public class VideoProcessingWorker(
    IServiceScopeFactory scopeFactory,
    ProcessingQueue queue,
    FfmpegSegmenter segmenter,
    PlacementService placement,
    TimeProvider clock,
    IOptions<CoordinatorOptions> options,
    ILogger<VideoProcessingWorker> logger) : BackgroundService
{
    private const int MaxErrorLength = 1000;

    /// <summary>
    /// Runs BEFORE the web server starts accepting uploads (hosted services start first), so it can't mistake a
    /// video uploaded a moment ago for one left over from a crash.
    /// </summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await RecoverInterruptedVideosAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var videoId in queue.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await ProcessAsync(videoId, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // ProcessAsync handles its own failures; this is the last safety net. An exception escaping a
                    // BackgroundService would stop the whole application.
                    logger.LogError(ex, "Unexpected error while processing video {VideoId}", videoId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>
    /// The queue lives in memory, so after a restart any video still marked "Processing" will never be picked up.
    /// Mark those as Failed (the user can see what happened and upload again) and remove their leftover files.
    /// </summary>
    private async Task RecoverInterruptedVideosAsync(CancellationToken cancellationToken)
    {
        var startedAt = clock.GetUtcNow().UtcDateTime;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CoordinatorDb>();

        var interrupted = await db.Videos
            .Where(v => v.Status == VideoStatus.Processing && v.CreatedAt <= startedAt)
            .Select(v => v.Id)
            .ToListAsync(cancellationToken);

        foreach (var id in interrupted)
        {
            await db.Videos.Where(v => v.Id == id).ExecuteUpdateAsync(
                s => s.SetProperty(v => v.Status, VideoStatus.Failed)
                      .SetProperty(v => v.Error, "coordinator restarted during processing"), cancellationToken);
            DeleteWorkFolder(id);
        }

        if (interrupted.Count > 0)
            logger.LogWarning("{Count} video(s) were still processing when the Coordinator stopped; marked as Failed", interrupted.Count);
    }

    private async Task ProcessAsync(string videoId, CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var clockWatch = Stopwatch.StartNew();

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CoordinatorDb>();
        // Resolved per video (not injected into this singleton) so the HTTP handler pool is refreshed properly.
        var nodes = scope.ServiceProvider.GetRequiredService<NodeClient>();

        var video = await db.Videos.FirstOrDefaultAsync(v => v.Id == videoId, stoppingToken);
        if (video is null || video.Status != VideoStatus.Processing)
        {
            logger.LogWarning("Skipping video {VideoId}: not found or no longer Processing", videoId);
            DeleteWorkFolder(videoId);
            return;
        }

        logger.LogInformation("Processing video {VideoId} (\"{Title}\")", videoId, video.Title);

        try
        {
            var folder = WorkFolder(videoId);
            var input = Directory.GetFiles(folder, "input.*").FirstOrDefault()
                        ?? throw new InvalidOperationException("the uploaded file is missing from the work folder");

            // 1. Cut the video into ~4 s segments.
            var segmentFiles = await segmenter.SegmentAsync(input, Path.Combine(folder, "segments"), stoppingToken);

            // 2. Decide which nodes get which segment.
            var plan = placement.CreatePlan();
            if (plan.NodeCount < settings.MinCopiesForReady)
                throw new InvalidOperationException($"not enough storage nodes alive ({plan.NodeCount}, need {settings.MinCopiesForReady})");

            // 3. Store every segment. In order; the copies of one segment go out in parallel.
            var rows = new List<Segment>(segmentFiles.Count);
            var copiesStored = 0;
            foreach (var segment in segmentFiles)
            {
                var bytes = await File.ReadAllBytesAsync(segment.Path, stoppingToken);
                var hash = ChunkHash.Compute(bytes);

                var attempts = await Task.WhenAll(plan.NodesFor(segment.Index).Select(async node =>
                    (node.NodeId, Stored: await nodes.PutChunkAsync(node.Address, hash, bytes, stoppingToken))));
                var storedOn = attempts.Where(a => a.Stored).Select(a => a.NodeId).ToList();

                // Record where the copies are. Sequential on purpose: a DbContext is not thread-safe.
                foreach (var nodeId in storedOn)
                    await db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO ChunkLocations (Hash, NodeId) VALUES ({hash}, {nodeId})", stoppingToken);

                if (storedOn.Count < settings.MinCopiesForReady)
                    throw new InvalidOperationException(
                        $"could not store segment {segment.Index} on enough nodes ({storedOn.Count} of the required {settings.MinCopiesForReady} copies)");

                copiesStored += storedOn.Count;
                rows.Add(new Segment { VideoId = videoId, Index = segment.Index, Hash = hash, Duration = segment.Duration, SizeBytes = bytes.Length });
            }

            // 4. Publish. Segments and the Ready status are written in ONE SaveChanges (one transaction), so a manifest
            //    can never be seen half-built: until now the video had no segments at all.
            db.Segments.AddRange(rows);
            video.SegmentCount = rows.Count;
            video.DurationSeconds = rows.Sum(r => r.Duration);
            video.Status = VideoStatus.Ready;
            video.Error = null;
            await db.SaveChangesAsync(stoppingToken);

            logger.LogInformation("Video {VideoId} is READY: {Count} segments, {Duration:F0} s, {Copies} copies stored in {Seconds:F1} s",
                videoId, rows.Count, video.DurationSeconds, copiesStored, clockWatch.Elapsed.TotalSeconds);
        }
        catch (Exception ex)
        {
            var reason = ex is OperationCanceledException ? "coordinator stopped during processing" : ex.Message;
            logger.LogWarning("Video {VideoId} FAILED: {Reason}", videoId, reason);
            await MarkFailedAsync(videoId, reason);

            if (ex is OperationCanceledException)
                throw;
        }
        finally
        {
            DeleteWorkFolder(videoId); // the original and the segment files are no longer needed
        }
    }

    /// <summary>Written with its own context and no cancellation: it must work even if the one used so far is in a bad state or the app is stopping.</summary>
    private async Task MarkFailedAsync(string videoId, string reason)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CoordinatorDb>();
            var error = reason.Length <= MaxErrorLength ? reason : reason[..MaxErrorLength];
            await db.Videos.Where(v => v.Id == videoId).ExecuteUpdateAsync(
                s => s.SetProperty(v => v.Status, VideoStatus.Failed).SetProperty(v => v.Error, error));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not mark video {VideoId} as Failed", videoId);
        }
    }

    private string WorkFolder(string videoId) => Path.Combine(Path.GetFullPath(options.Value.WorkDir), videoId);

    private void DeleteWorkFolder(string videoId)
    {
        try
        {
            var folder = WorkFolder(videoId);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not delete the work folder of video {VideoId}: {Reason}", videoId, ex.Message);
        }
    }
}

