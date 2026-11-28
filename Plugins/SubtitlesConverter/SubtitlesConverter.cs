using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;

using UtfUnknown;

namespace FlyleafLib.Plugins.SubtitlesConverter;

public partial class SubtitlesConverter : PluginBase
{
    public new int Priority { get; set; } = 2000;

    static SubtitlesConverter() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public override void OnOpenExternalSubtitles()
    {
        var subtitles = Selected.ExternalSubtitlesStream;
        string source = subtitles.Url;
        if (subtitles.Converted || !File.Exists(source))
            return;

        string extension = Path.GetExtension(source);
        string format = extension.ToLowerInvariant();
        if (format is not (".srt" or ".ass" or ".ssa" or ".text" or ".vtt" or ".sub") ||
            (format == ".sub" && File.Exists(Path.ChangeExtension(source, ".idx"))))
            return;

        try
        {
            byte[] bytes = File.ReadAllBytes(source);
            var (encoding, preambleLength) = DetectEncoding(bytes, out string detection);
            if (encoding == null)
            {
                Log.Warn($"Could not determine the subtitle encoding for {Path.GetFileName(source)}");
                return;
            }

            var body = bytes.AsSpan(preambleLength);
            bool isUtf8 = encoding.CodePage == Encoding.UTF8.CodePage;
            if (format == ".sub")
            {
                // MicroDVD starts with consecutive frame numbers in braces. Other .sub files
                // can contain bitmap packets even when the companion .idx is missing.
                Span<char> prefix = stackalloc char[512];
                int written = encoding.GetDecoder().GetChars(body[..Math.Min(body.Length, 512)], prefix, flush: false);
                if (!MicroDvdStart().IsMatch(prefix[..written]))
                    return;
            }

            // Older Flyleaf releases only report the provider that registered the stream.
            bool downloaded = subtitles.Downloaded && (subtitles.GetTag(typeof(IDownloadSubtitles).FullName) is true ||
                (subtitles.PluginName != null && Handler.PluginsDownloadSubtitles.ContainsKey(subtitles.PluginName)));
            if (isUtf8 && !downloaded)
            {
                subtitles.Converted = true;
                return;
            }

            string folder = Path.GetFullPath(Path.Combine(Playlist.FolderBase, Selected.Folder, "Subs"));
            if (isUtf8 && string.Equals(Path.GetDirectoryName(Path.GetFullPath(source)), folder, StringComparison.OrdinalIgnoreCase))
            {
                subtitles.Converted = true;
                return;
            }

            if (!isUtf8)
            {
                string content = DecodeSubtitle(body, encoding);
                if (content.Contains('\0'))
                    return;
                bytes = Encoding.UTF8.GetBytes(content);
            }

            string sourceStem = Path.GetFileNameWithoutExtension(source);
            string stem = downloaded ? sourceStem : Path.GetFileNameWithoutExtension(Selected.OriginalTitle);
            if (string.IsNullOrWhiteSpace(stem))
                stem = sourceStem;

            string language = subtitles.Language?.IdSubLanguage ?? "und";
            string name = $"{Utils.GetValidFileName(stem)}.{language}.utf8";
            string destination = SaveSubtitle(folder, name, extension, bytes);
            subtitles.Url = destination;
            subtitles.Converted = true;
            Log.Info($"Saved {Path.GetFileName(destination)} from {encoding.WebName} ({detection})");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Error($"Subtitle conversion failed for {Path.GetFileName(source)} ({e.Message})");
        }
    }

    static (Encoding Encoding, int PreambleLength) DetectEncoding(ReadOnlySpan<byte> bytes, out string detection)
    {
        detection = "byte order mark";
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }))
            return (StrictEncoding(12000), 4);
        if (bytes.StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF }))
            return (StrictEncoding(12001), 4);
        if (bytes.StartsWith(Encoding.Unicode.Preamble))
            return (StrictEncoding(1200), 2);
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble))
            return (StrictEncoding(1201), 2);

        detection = "validated UTF-8";
        if (Utf8.IsValid(bytes) && !bytes.Contains((byte)0))
            return (StrictEncoding(65001), bytes.StartsWith(Encoding.UTF8.Preamble) ? 3 : 0);
        if (bytes.StartsWith(Encoding.UTF8.Preamble) || bytes.Contains((byte)0))
            return (null, 0);

        foreach (var candidate in CharsetDetector.DetectFromBytes(bytes).Details)
        {
            if (candidate.Encoding is not { } encoding || encoding.CodePage is 65001 or 20127)
                continue;

            detection = $"UTF.Unknown, confidence {candidate.Confidence:P0}";
            return (StrictEncoding(encoding.CodePage), 0);
        }

        int codePage = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        detection = "current culture fallback";
        return codePage is 0 or 65001 or 20127 ? (null, 0) : (StrictEncoding(codePage), 0);
    }

    static Encoding StrictEncoding(int codePage) =>
        Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    static string DecodeSubtitle(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        string text = encoding.GetString(bytes);
        if (encoding.CodePage != 28597)
            return text;

        // .NET's code page 28597 uses an older Greek mapping for these five bytes.
        // Use the ISO 8859-7:2003 characters for detected ISO Greek subtitles.
        return text.Replace('\u02BD', '\u2018').Replace('\u02BC', '\u2019')
            .Replace('\uF7C2', '\u20AC').Replace('\uF7C3', '\u20AF').Replace('\uF7C4', '\u037A');
    }

    static string SaveSubtitle(string folder, string name, string extension, byte[] bytes)
    {
        Directory.CreateDirectory(folder);
        string temporary = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (file)
                file.Write(bytes);

            for (int index = 0; index <= 100; index++)
            {
                string suffix = index == 0 ? "" : $" ({index})";
                string destination = Path.Combine(folder, name + suffix + extension);
                if (!File.Exists(destination))
                {
                    try
                    {
                        File.Move(temporary, destination);
                        return destination;
                    }
                    catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && File.Exists(destination))
                    {
                        // Another writer claimed the name. SMB can report access denied
                        // when the destination file is already open.
                    }
                }

                if (HasSameContent(destination, bytes))
                    return destination;
            }

            throw new IOException("No subtitle filename is available");
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    static bool HasSameContent(string path, byte[] bytes)
    {
        try
        {
            return new FileInfo(path).Length == bytes.Length &&
                bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Retain this entry point for callers of the packaged plugin.
    public bool Convert(string fileNameIn, string fileNameOut, Encoding input, Encoding output)
    {
        try
        {
            using var reader = new StreamReader(fileNameIn, input);
            using var writer = new StreamWriter(fileNameOut, false, output);
            writer.Write(reader.ReadToEnd());
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Error($"Convert Error: {e.Message}");
            return false;
        }
    }

    [GeneratedRegex(@"\A\s*(?:\{-?[0-9]+\}\{(?:-?[0-9]+)?\}|\{DEFAULT\}\{\})")]
    private static partial Regex MicroDvdStart();
}
