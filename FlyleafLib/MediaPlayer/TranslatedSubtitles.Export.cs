using System.Linq;

using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.MediaFramework.MediaSubtitles;
using FlyleafLib.Plugins;

namespace FlyleafLib.MediaPlayer;

public sealed partial class TranslatedSubtitles
{
    readonly object operationGate = new();
    ExportJob export;
    int exportProgress;

    sealed class ExportJob(CancellationTokenSource cancellation, TranslationWork resume)
    {
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal TranslationWork Resume { get; set; } = resume;
    }

    SubtitlesStream ExportTrack => !player.IsDisposed && !player.GeneratedSubtitles.IsSelected &&
        player.Subtitles.IsOpened && !player.SubtitlesDecoder.HasLyrics ? player.SubtitlesDecoder.SubtitlesStream : null;

    public bool CanExport => Provider != null && SubtitleFileReadAhead.CanExport(ExportTrack);
    public bool IsExporting => Volatile.Read(ref export) != null;

    /// <summary>Percentage completed, or -1 when the subtitle source has no known duration.</summary>
    public int ExportProgress => Volatile.Read(ref exportProgress);

    /// <summary>Translates a complete text track into a UTF-8 SubRip file.</summary>
    public async Task ExportSrtAsync(string path, string sourceLanguage, string targetLanguage,
        IProgress<double> progress = null, CancellationToken cancellationToken = default)
    {
        path = SrtFile.GetDestination(path);
        cancellationToken.ThrowIfCancellationRequested();
        ExportJob job;
        ISubtitleTranslator provider;
        SubtitleFileReadAhead.Source source;
        lock (operationGate)
        {
            if (IsExporting)
                throw new InvalidOperationException("A translated subtitle export is already in progress.");
            provider = Provider;
            var track = ExportTrack;
            source = SubtitleFileReadAhead.Capture(track, player.decoder, forExport: true);
            if (provider == null || source == null)
                throw new InvalidOperationException("Select a text subtitle track from a file or seekable web video.");
            ValidateLanguages(provider, sourceLanguage, targetLanguage);
            if (Uri.TryCreate(source.Path, UriKind.Absolute, out var address) && address.IsFile &&
                string.Equals(path, Path.GetFullPath(address.LocalPath), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a different file to preserve the source subtitles.");

            job = new(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken), Current);
            Volatile.Write(ref preferredLanguages, new(track, sourceLanguage, targetLanguage));
            Volatile.Write(ref exportProgress, source.Duration > 0 ? 0 : -1);
            Volatile.Write(ref export, job);
            StopPlayback();
        }
        RaiseUI(nameof(IsExporting));
        RaiseUI(nameof(ExportProgress));

        try
        {
            var token = job.Cancellation.Token;
            await Task.Run(async () =>
            {
                await inference.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var cues = TranslateTrack(source, provider, sourceLanguage, targetLanguage, ReportProgress, token);
                    await SrtFile.WriteAsync(path, cues, token).ConfigureAwait(false);
                    ReportProgress(1);
                }
                finally { inference.Release(); }
            }, token).ConfigureAwait(false);
        }
        finally
        {
            lock (operationGate)
            {
                Volatile.Write(ref export, null);
                job.Cancellation.Dispose();
                if (!player.IsDisposed && job.Resume is { } resume && ReferenceEquals(Source, resume.Source))
                {
                    try { StartPlayback(resume.SourceLanguage, resume.TargetLanguage); }
                    catch (Exception ex) { player.Log.Warn($"Could not resume subtitle translation: {ex.Message}"); }
                }
            }
            RaiseUI(nameof(IsExporting));
        }

        void ReportProgress(double fraction)
        {
            int percent = (int)(fraction * 100);
            if (Interlocked.Exchange(ref exportProgress, percent) == percent)
                return;
            RaiseUI(nameof(ExportProgress));
            progress?.Report(fraction);
        }
    }

    public void CancelExport()
    {
        lock (operationGate)
            export?.Cancellation.Cancel();
    }

    static IEnumerable<TranscriptionCue> TranslateTrack(SubtitleFileReadAhead.Source source, ISubtitleTranslator provider,
        string from, string to, Action<double> progress, CancellationToken token)
    {
        using var reader = new SubtitleFileReadAhead(source, token);
        using var translator = provider.OpenForExport(from, to);
        var translated = new List<TranscriptionCue>();
        var cache = new Dictionary<string, string>(StringComparer.Ordinal);
        string previousSource = null;
        long through = 0;
        while (reader.ReadBounded(token, long.MaxValue, out _) is { } cue)
        {
            long start = Math.Max(0, cue.Start);
            if (cue.End <= start || string.IsNullOrWhiteSpace(cue.Text))
                continue;
            string text = cue.Text.Trim();
            if (source.SmoothWebVttRollup && translated.Count > 0 && translated[^1].Start == start && text == previousSource)
            {
                // A WebVTT bridge extends the same caption and emits no extra SRT entry.
                var previous = translated[^1];
                translated[^1] = previous with { End = Math.Max(previous.End, cue.End) };
            }
            else
            {
                if (!cache.TryGetValue(text, out string output))
                {
                    output = translator.Translate(text, token);
                    cache[text] = output = string.IsNullOrWhiteSpace(output) ? text : output;
                }
                translated.Add(new(start, cue.End, output));
            }
            previousSource = text;
            through = Math.Max(through, cue.End);
            if (source.Duration > 0)
                progress(Math.Min(0.99, (double)through / source.Duration));
        }
        if (translated.Count == 0)
            throw new IOException("The selected track contains no text cues to export.");
        return translated.OrderBy(cue => cue.Start);
    }
}
