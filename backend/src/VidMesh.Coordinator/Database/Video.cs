using VidMesh.Shared;

namespace VidMesh.Coordinator;

/// <summary>One uploaded video. Created as <see cref="VideoStatus.Processing"/>, ends as Ready or Failed.</summary>
public class Video
{
    /// <summary>Time-ordered GUID in "N" format (no dashes).</summary>
    public required string Id { get; set; }

    public required string Title { get; set; }

    public VideoStatus Status { get; set; } = VideoStatus.Processing;

    /// <summary>Filled in when the video becomes Ready.</summary>
    public int SegmentCount { get; set; }

    /// <summary>Total length in seconds. Filled in when the video becomes Ready.</summary>
    public double DurationSeconds { get; set; }

    /// <summary>UTC. Stored as <see cref="DateTime"/> because SQLite can't sort or compare DateTimeOffset.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Why processing failed. Null unless Status is Failed.</summary>
    public string? Error { get; set; }

    public List<Segment> Segments { get; set; } = [];
}
