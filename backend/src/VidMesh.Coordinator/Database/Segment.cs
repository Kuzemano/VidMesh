namespace VidMesh.Coordinator;

/// <summary>
/// One ~4 s piece of a video, in playback order. Rows are written only when the video becomes Ready
/// (in one transaction), so a manifest built from them can never be partial.
/// </summary>
public class Segment
{
    public required string VideoId { get; set; }

    /// <summary>Position in the video, starting at 0.</summary>
    public int Index { get; set; }

    /// <summary>SHA-256 of the segment's bytes: its name and its integrity check. Not unique: an identical segment can appear in two videos.</summary>
    public required string Hash { get; set; }

    public double Duration { get; set; }

    public long SizeBytes { get; set; }

    public Video? Video { get; set; }
}
