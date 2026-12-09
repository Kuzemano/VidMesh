namespace VidMesh.Shared;

public record VideoDto(
    string VideoId,
    string Title,
    VideoStatus Status,
    int SegmentCount,
    double DurationSeconds,
    DateTime CreatedAt,
    string? Error,
    string? PlaybackUrl);
