using System.Globalization;
using System.Text;
using VidMesh.Shared;

namespace VidMesh.Gateway;

/// <summary>Turns a manifest into the HLS playlist (.m3u8) that hls.js, VLC, ffmpeg and Safari understand.</summary>
public static class PlaylistBuilder
{
    public static string Build(ManifestDto manifest)
    {
        var segments = manifest.Segments.OrderBy(s => s.Index).ToList();

        // Must be a whole number at least as large as every segment, or players complain.
        var targetDuration = segments.Count == 0 ? 1 : (int)Math.Ceiling(segments.Max(s => s.Duration));

        var text = new StringBuilder();
        text.Append("#EXTM3U\n");
        text.Append("#EXT-X-VERSION:3\n");
        text.Append($"#EXT-X-TARGETDURATION:{targetDuration}\n");
        text.Append("#EXT-X-MEDIA-SEQUENCE:0\n");
        text.Append("#EXT-X-PLAYLIST-TYPE:VOD\n");

        foreach (var segment in segments)
        {
            // InvariantCulture: a decimal COMMA (Macedonian regional settings) would break the playlist.
            text.Append("#EXTINF:").Append(segment.Duration.ToString("0.000", CultureInfo.InvariantCulture)).Append(",\n");
            // Starts with "/", so it resolves against whatever host and port the playlist itself was fetched from.
            text.Append("/chunks/").Append(segment.Hash).Append(".ts\n"); // ".ts": ffmpeg and some players refuse segment URLs without a file extension
        }

        text.Append("#EXT-X-ENDLIST\n");
        return text.ToString();
    }
}
