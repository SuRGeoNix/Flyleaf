using System.Text.RegularExpressions;

namespace FlyleafLib.MediaFramework.MediaDemuxer;

public unsafe partial class Demuxer
{
    internal const string LyricsOffsetMetadata = "lrc_offset_ms";

    internal static Stream ReadLocalLyrics(string path)
    {
        // Normalize the BOM and preserve the offset as metadata. FFmpeg has used
        // different timestamp units for the native offset tag across versions.
        string text = File.ReadAllText(path);
        text = LyricsOffsetTag().Replace(text, "[" + LyricsOffsetMetadata + ":$1]");
        return new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
    }

    [GeneratedRegex(@"(?im)^[ \t]*\[offset:[ \t]*([+-]?[0-9]+)[ \t]*\]", RegexOptions.CultureInvariant)]
    private static partial Regex LyricsOffsetTag();
}
