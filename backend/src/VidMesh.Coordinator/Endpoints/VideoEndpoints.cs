using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>Video endpoints (protocol P1): what the frontend calls to upload and to list videos.</summary>
public static class VideoEndpoints
{
    private const int MaxTitleLength = 200;
    private static readonly string[] AllowedExtensions = [".mp4", ".mov", ".mkv", ".webm"];

    public static IEndpointRouteBuilder MapVideoEndpoints(this IEndpointRouteBuilder app)
    {
        // The upload size limit comes from configuration, read once when the endpoints are mapped.
        var maxUploadBytes = app.ServiceProvider.GetRequiredService<IOptions<CoordinatorOptions>>().Value.MaxUploadMb * 1024L * 1024L;

        var videos = app.MapGroup("/videos").WithTags("Videos");

        videos.MapPost("/", Upload)
            .DisableAntiforgery() // otherwise any file upload is rejected with 400 (no cookies/login here, so nothing to forge)
            .WithMetadata(new RequestSizeLimitAttribute(maxUploadBytes))                                  // Kestrel's own limit (~30 MB by default)
            .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = maxUploadBytes })   // the form parser's separate limit
            .WithSummary("Upload a video (multipart form: 'file' + 'title'). Returns 202 immediately; poll GET /videos/{id} for progress.")
            .Produces<UploadAcceptedDto>(StatusCodes.Status202Accepted)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status413PayloadTooLarge)
            .Produces<ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        videos.MapGet("/", List)
            .WithSummary("All videos, newest first.")
            .Produces<IReadOnlyList<VideoDto>>();

        videos.MapGet("/{id}", Get)
            .WithSummary("One video. Poll this after uploading until status is Ready (or Failed).")
            .Produces<VideoDto>()
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        videos.MapGet("/{id}/manifest", GetManifest).RequireClusterKey()
            .WithSummary("Internal (used by the Gateway). The ordered segment list of a Ready video.")
            .Produces<ManifestDto>()
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ErrorResponse>(StatusCodes.Status409Conflict);

        return app;
    }

    private static async Task<IResult> List(CoordinatorDb db, IOptions<CoordinatorOptions> options, CancellationToken cancellationToken)
    {
        var videos = await db.Videos.AsNoTracking().OrderByDescending(v => v.CreatedAt).ToListAsync(cancellationToken);
        return TypedResults.Ok(videos.Select(v => ToDto(v, options.Value.PublicGatewayUrl)).ToList());
    }

    private static async Task<IResult> Get(string id, CoordinatorDb db, IOptions<CoordinatorOptions> options, CancellationToken cancellationToken)
    {
        var video = await db.Videos.AsNoTracking().FirstOrDefaultAsync(v => v.Id == id, cancellationToken);
        return video is null
            ? Error(StatusCodes.Status404NotFound, "video not found")
            : TypedResults.Ok(ToDto(video, options.Value.PublicGatewayUrl));
    }

    private static async Task<IResult> GetManifest(string id, CoordinatorDb db, CancellationToken cancellationToken)
    {
        var video = await db.Videos.AsNoTracking().FirstOrDefaultAsync(v => v.Id == id, cancellationToken);
        if (video is null)
            return Error(StatusCodes.Status404NotFound, "video not found");

        // A manifest exists only for a finished video, so one can never be seen half-built.
        if (video.Status != VideoStatus.Ready)
            return Error(StatusCodes.Status409Conflict, "video not ready");

        var segments = await db.Segments.AsNoTracking()
            .Where(s => s.VideoId == id)
            .OrderBy(s => s.Index)
            .Select(s => new SegmentDto(s.Index, s.Hash, s.Duration, s.SizeBytes))
            .ToArrayAsync(cancellationToken);

        return TypedResults.Ok(new ManifestDto(video.Id, video.Title, segments));
    }

    /// <summary>The one place a database row becomes the JSON the frontend sees, so the list and the single-video endpoint always agree.</summary>
    private static VideoDto ToDto(Video video, string publicGatewayUrl) => new(
        video.Id,
        video.Title,
        video.Status,
        video.SegmentCount,
        video.DurationSeconds,
        video.CreatedAt,
        video.Error,
        // Only a Ready video can be played.
        video.Status == VideoStatus.Ready ? $"{publicGatewayUrl.TrimEnd('/')}/watch/{video.Id}/index.m3u8" : null);

    private static async Task<IResult> Upload(
        IFormFile? file,
        [FromForm] string? title,
        CoordinatorDb db,
        NodeRegistry registry,
        ProcessingQueue queue,
        IOptions<CoordinatorOptions> options,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        // 1. Validate. (The framework has already read the whole upload before this method runs.)
        if (file is null || file.Length == 0)
            return Error(StatusCodes.Status400BadRequest, "file is required and must not be empty");

        title = title?.Trim();
        if (string.IsNullOrEmpty(title))
            return Error(StatusCodes.Status400BadRequest, "title is required");
        if (title.Length > MaxTitleLength)
            return Error(StatusCodes.Status400BadRequest, $"title must be at most {MaxTitleLength} characters");

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        var looksLikeVideo = file.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                             || AllowedExtensions.Contains(extension);
        if (!looksLikeVideo)
            return Error(StatusCodes.Status400BadRequest, "file must be a video (mp4, mov, mkv or webm)");

        // 2. Refuse early if there is nowhere to put the chunks, instead of processing for a minute and then failing.
        var settings = options.Value;
        if (registry.GetAlive().Count < settings.MinCopiesForReady)
            return Error(StatusCodes.Status503ServiceUnavailable, "not enough storage nodes");

        // 3. A time-ordered id: ids sort in the order videos were uploaded. "N" = 32 hex characters, no dashes.
        var videoId = Guid.CreateVersion7().ToString("N");

        // 4. Save the original where the worker will find it. The client's file name is NEVER used in the path
        //    (it could contain "../"): only a whitelisted extension is kept, and ffmpeg identifies the format by content anyway.
        var folder = Path.Combine(Path.GetFullPath(settings.WorkDir), videoId);
        var storedName = "input" + (AllowedExtensions.Contains(extension) ? extension : ".video");

        try
        {
            Directory.CreateDirectory(folder);
            await using (var target = new FileStream(Path.Combine(folder, storedName), FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, bufferSize: 81920, FileOptions.Asynchronous))
            {
                await file.CopyToAsync(target, cancellationToken);
            }

            // 5. Record it. Written BEFORE queueing, so the worker always finds the row it is going to update.
            db.Videos.Add(new Video { Id = videoId, Title = title, Status = VideoStatus.Processing, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Client disconnected mid-copy, disk full, database error...: leave nothing behind.
            TryDeleteFolder(folder);
            throw;
        }

        // 6. Hand over to the background worker.
        queue.Enqueue(videoId);

        loggerFactory.CreateLogger("VidMesh.Videos").LogInformation(
            "Video {VideoId} accepted: \"{Title}\" ({SizeMb:F1} MB), queued for processing", videoId, title, file.Length / 1048576.0);

        // 7. 202 Accepted + a Location header pointing at the status URL.
        return TypedResults.Accepted($"/videos/{videoId}", new UploadAcceptedDto(videoId, VideoStatus.Processing));
    }

    private static void TryDeleteFolder(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private static IResult Error(int statusCode, string message)
        => TypedResults.Json(new ErrorResponse(message), statusCode: statusCode);
}
