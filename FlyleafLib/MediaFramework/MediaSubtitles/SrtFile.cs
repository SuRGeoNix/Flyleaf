using System.Globalization;

using FlyleafLib.Plugins;

namespace FlyleafLib.MediaFramework.MediaSubtitles;

internal static class SrtFile
{
    internal static string GetDestination(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!string.Equals(Path.GetExtension(path), ".srt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a filename with an .srt extension.", nameof(path));
        return Path.GetFullPath(path);
    }

    internal static async Task WriteAsync(string path, IEnumerable<TranscriptionCue> cues, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var writer = new StreamWriter(new FileStream(temporary, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false)))
            {
                int index = 0;
                foreach (var cue in cues)
                {
                    token.ThrowIfCancellationRequested();
                    var text = cue.Text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    await writer.WriteAsync($"{++index}\r\n{FormatTime(cue.Start)} --> {FormatTime(cue.End)}\r\n{string.Join("\r\n", text)}\r\n\r\n")
                        .ConfigureAwait(false);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            temporary = null;
        }
        finally
        {
            if (temporary != null)
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static string FormatTime(long ticks)
    {
        var time = TimeSpan.FromTicks(ticks);
        return string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00},{time.Milliseconds:000}");
    }
}
