namespace VidMesh.Coordinator;

/// <summary>Coordinator settings. Bound from the "Coordinator" config section (env: Coordinator__*).</summary>
public class CoordinatorOptions
{
    public const string SectionName = "Coordinator";

    /// <summary>A node that hasn't been heard from for this long is considered dead.</summary>
    public int NodeDeadAfterSeconds { get; set; } = 30;

    /// <summary>Folder for uploaded originals while they wait to be processed (each video gets its own subfolder).</summary>
    public string WorkDir { get; set; } = "./data/work";

    /// <summary>Largest accepted upload.</summary>
    public int MaxUploadMb { get; set; } = 500;

    /// <summary>How many nodes should hold a copy of every chunk.</summary>
    public int ReplicationFactor { get; set; } = 3;

    /// <summary>How often the repair loop looks for chunks with too few live copies.</summary>
    public int RepairIntervalSeconds { get; set; } = 10;

    /// <summary>At most this many new copies are ordered per repair pass, so a big failure can't flood the nodes.</summary>
    public int RepairBatchSize { get; set; } = 50;

    /// <summary>How many copy orders run at the same time.</summary>
    public int RepairParallelism { get; set; } = 4;

    /// <summary>A video becomes Ready only when EVERY segment has at least this many stored copies. Uploads are also refused when fewer nodes than this are alive.</summary>
    public int MinCopiesForReady { get; set; } = 2;

    /// <summary>The ffmpeg executable: a name on PATH ("ffmpeg") or a full path.</summary>
    public string FfmpegPath { get; set; } = "ffmpeg";

    /// <summary>ffmpeg is killed if it runs longer than this (fractions allowed, e.g. 0.5 = 30 s).</summary>
    public double FfmpegTimeoutMinutes { get; set; } = 10;

    /// <summary>The Gateway's address as the BROWSER sees it (not the Docker-internal name). Used to build each video's playbackUrl.</summary>
    public string PublicGatewayUrl { get; set; } = "http://localhost:5100";
}
