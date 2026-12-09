using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace VidMesh.Coordinator;

/// <summary>One cut piece of a video: its position, where the file is, and how long it plays.</summary>
public sealed record SegmentFile(int Index, string Path, double Duration);

/// <summary>
/// Cuts an uploaded video into ~4 second HLS segments (.ts files) by running ffmpeg.
/// The video is re-encoded (H.264 + AAC) with a keyframe forced every 4 seconds, so every segment starts on a keyframe
/// and can be played on its own, and the segments come out evenly sized.
/// </summary>
public class FfmpegSegmenter(IOptions<CoordinatorOptions> options, ILogger<FfmpegSegmenter> logger)
{
    private const string PlaylistName = "out.m3u8";

    /// <summary>
    /// Runs ffmpeg on <paramref name="inputPath"/> and writes seg0.ts, seg1.ts, ... plus out.m3u8 into
    /// <paramref name="outputDir"/>. Returns the segments in playback order with their real durations.
    /// Throws with ffmpeg's own error message if it fails, and kills ffmpeg on timeout or cancellation.
    /// </summary>
    public async Task<IReadOnlyList<SegmentFile>> SegmentAsync(string inputPath, string outputDir, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        Directory.CreateDirectory(outputDir);

        var startInfo = new ProcessStartInfo
        {
            FileName = settings.FfmpegPath,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        // One argument per entry: no shell, so no quoting problems (the expr: argument contains commas and parentheses).
        foreach (var argument in BuildArguments(inputPath, outputDir))
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        var clock = Stopwatch.StartNew();

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"ffmpeg could not be started (looked for '{settings.FfmpegPath}'): {ex.Message}", ex);
        }

        // Read ffmpeg's error output WHILE it runs. If nobody reads it, its pipe buffer fills up and ffmpeg freezes forever.
        var errorOutput = process.StandardError.ReadToEndAsync();

        var timeout = TimeSpan.FromMinutes(settings.FfmpegTimeoutMinutes);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            await KillAsync(process);
            if (cancellationToken.IsCancellationRequested)
                throw; // the app is shutting down
            throw new TimeoutException($"ffmpeg did not finish within {settings.FfmpegTimeoutMinutes:0.##} minutes and was stopped");
        }

        var stderr = await errorOutput;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffmpeg failed (exit code {process.ExitCode}): {Tail(stderr)}");

        var segments = ReadPlaylist(Path.Combine(outputDir, PlaylistName), outputDir);
        logger.LogInformation("ffmpeg cut {File} into {Count} segments in {Seconds:F1} s",
            Path.GetFileName(inputPath), segments.Count, clock.Elapsed.TotalSeconds);
        return segments;
    }

    private static IEnumerable<string> BuildArguments(string inputPath, string outputDir)
    {
        return
        [
            "-hide_banner", "-loglevel", "error", // only real errors on stderr, so the message we keep is short
            "-nostdin",                            // never wait for keyboard input
            "-y", "-i", inputPath,
            "-map", "0:v:0", "-map", "0:a:0?",     // first video track + first audio track if there is one (ignore extra tracks/subtitles)
            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", // H.264 needs even dimensions
            "-c:v", "libx264", "-preset", "veryfast", // H.264 plays in every browser; veryfast keeps processing quick
            "-pix_fmt", "yuv420p",                 // some inputs use colour formats browsers can't decode
            "-sc_threshold", "0",                  // no extra keyframes at scene cuts: segments stay evenly sized
            "-force_key_frames", "expr:gte(t,n_forced*4)", // a keyframe exactly every 4 s
            "-c:a", "aac", "-b:a", "128k", "-ac", "2",
            "-f", "hls", "-hls_time", "4", "-hls_playlist_type", "vod",
            "-hls_segment_filename", Path.Combine(outputDir, "seg%d.ts"),
            Path.Combine(outputDir, PlaylistName)
        ];
    }

    /// <summary>
    /// Reads ffmpeg's playlist. Each "#EXTINF:4.000000," line carries a duration and the NEXT line is that segment's file.
    /// The real durations come from here (the last segment is shorter) instead of being calculated.
    /// </summary>
    private static List<SegmentFile> ReadPlaylist(string playlistPath, string outputDir)
    {
        if (!File.Exists(playlistPath))
            throw new InvalidOperationException("ffmpeg finished but produced no playlist");

        var segments = new List<SegmentFile>();
        var lines = File.ReadAllLines(playlistPath);

        for (var i = 0; i < lines.Length - 1; i++)
        {
            const string prefix = "#EXTINF:";
            if (!lines[i].StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var durationText = lines[i][prefix.Length..].Split(',')[0];
            // InvariantCulture: on a machine with Macedonian regional settings the decimal separator is a comma.
            var duration = double.Parse(durationText, CultureInfo.InvariantCulture);

            var path = Path.Combine(outputDir, lines[i + 1].Trim());
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                throw new InvalidOperationException($"ffmpeg listed segment '{lines[i + 1].Trim()}' but it is missing or empty");

            segments.Add(new SegmentFile(segments.Count, path, duration));
        }

        if (segments.Count == 0)
            throw new InvalidOperationException("ffmpeg produced no segments (is the file a valid video?)");

        return segments;
    }

    private static async Task KillAsync(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* already exited */ }
        await process.WaitForExitAsync(CancellationToken.None);
    }

    /// <summary>The last part of ffmpeg's error output on one line: the useful bit, short enough to store as the video's Error.</summary>
    private static string Tail(string stderr)
    {
        var oneLine = string.Join(" | ", stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return oneLine.Length <= 600 ? oneLine : "..." + oneLine[^600..];
    }
}
