using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.MediaFramework.MediaSubtitles;
using FlyleafLib.Plugins;

namespace FlyleafLib.MediaPlayer;

/// <summary>Progressive speech captions and SubRip export for the current audio track.</summary>
public sealed class GeneratedSubtitles : NotifyPropertyChanged
{
    const long LiveLead = 6 * TimeSpan.TicksPerSecond;
    const long LiveBuffer = 8 * TimeSpan.TicksPerSecond;
    const int LiveBufferTimeoutMs = 8000;
    const int LiveStartupTimeoutMs = 18000;

    readonly Player player;
    readonly object gate = new();
    volatile SubtitleTranscription session;
    SubtitleTranscription exporting;
    volatile AudioStream audio;
    string error;
    SubtitleTranscriberInfo lastTranscriber;
    int downloading, exportProgress;

    internal GeneratedSubtitles(Player player) => this.player = player;

    ISubtitleTranscriber Provider => player.decoder.GetSubtitleTranscriber();

    public bool IsAvailable => Provider != null && player.Audio.IsOpened;
    public bool IsModelAvailable => Provider?.IsModelAvailable == true;
    public bool CanExport => IsAvailable && TranscriptionFileAudio.GetLocalUrl(player.Audio.Stream?.Demuxer) != null;
    public bool IsSelected => session?.Selected == true;
    public bool IsExporting { get { lock (gate) return exporting != null; } }
    public bool IsDownloadingModel => Volatile.Read(ref downloading) != 0;
    public int ExportProgress => Volatile.Read(ref exportProgress);
    public string Error => Volatile.Read(ref error);
    public SubtitleTranscriberInfo ActiveTranscriber => session?.Info ?? Volatile.Read(ref exporting)?.Info;
    public IReadOnlyList<SubtitleTranscriberChoice> RecognitionLanguages
        => Provider is ISubtitleTranscriberSettings provider &&
            player.Config.Plugins.TryGetValue(provider.Name, out var options) && options.ContainsKey("Language")
            ? provider.Languages : [];

    public string RecognitionLanguage => Provider is ISubtitleTranscriberSettings provider &&
        player.Config.Plugins.TryGetValue(provider.Name, out var options) && options.TryGetValue("Language", out string language)
        ? provider.GetLanguageCode(language) : null;

    /// <summary>Changes the speech recognition language and refreshes selected captions.</summary>
    public void SetRecognitionLanguage(string language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        if (Provider is not ISubtitleTranscriberSettings provider ||
            !player.Config.Plugins.TryGetValue(provider.Name, out var options) || !options.ContainsKey("Language"))
            throw new InvalidOperationException("The subtitle transcriber has no language setting.");
        string code = provider.GetLanguageCode(language) ??
            throw new ArgumentException("Choose a supported speech recognition language.", nameof(language));
        if (code == RecognitionLanguage)
            return;
        options["Language"] = code;
        if (IsSelected && IsModelAvailable)
            Start();
        RaiseUI(nameof(RecognitionLanguage));
    }

    internal int LiveAudioFrames => session is { Selected: true, Live.Buffered: true }
        ? (int)(LiveBuffer * AudioDecoder.OutputFrameRate / TimeSpan.TicksPerSecond) : 0;

    internal string Text
    {
        get
        {
            var current = session;
            return current?.Selected == true ? current.Text : null;
        }
    }

    public async Task DownloadModelAsync(CancellationToken cancellationToken = default)
    {
        var provider = Provider ?? throw new InvalidOperationException("No subtitle transcription plugin is available.");
        if (Interlocked.Exchange(ref downloading, 1) != 0)
            return;

        RaiseUI(nameof(IsDownloadingModel));
        try { await provider.DownloadModelAsync(cancellationToken).ConfigureAwait(false); }
        finally
        {
            Interlocked.Exchange(ref downloading, 0);
            RaiseUI(nameof(IsDownloadingModel));
            RaiseUI(nameof(IsModelAvailable));
        }
    }

    /// <summary>Selects generated captions for the current audio track.</summary>
    public void Start()
    {
        lock (gate)
        {
            var current = GetSession();
            current.Selected = true;
            player.Subtitles.SetEnabled(true);
            if (current.Live == null)
                Present(player.CurTime);
            current.Wake();
            if (current.Live?.Buffered == true)
            {
                SetLiveBuffer(LiveBuffer);
                if (player.IsPlaying)
                    player.requiresBuffering = true;
            }
        }
        NotifySelectionChanged();
    }

    /// <summary>Returns to the previously selected subtitles and keeps generated file cues for reuse.</summary>
    public void Stop()
    {
        lock (gate)
        {
            var current = session;
            if (current?.Selected != true)
                return;
            current.Selected = false;
            current.Live?.Reset();
            current.Wake();
            if (current.Live != null)
                ResetSource();
        }
        NotifySelectionChanged();
    }

    /// <summary>Writes a complete UTF-8 SubRip file, reusing cues already generated for this track.</summary>
    public async Task ExportSrtAsync(string path, IProgress<double> progress = null, CancellationToken cancellationToken = default)
    {
        path = SrtFile.GetDestination(path);
        cancellationToken.ThrowIfCancellationRequested();
        Task work;
        SubtitleTranscription current;
        lock (gate)
        {
            if (exporting != null)
                throw new InvalidOperationException("An export is already in progress.");
            if (!CanExport)
                throw new InvalidOperationException("Subtitle export requires a seekable local file.");

            current = GetSession(keepSelection: true);
            Interlocked.Exchange(ref exportProgress, 0);
            work = current.ExportAsync(path, new ExportReporter(this, progress), cancellationToken);
            exporting = current;
        }
        RaiseUI(nameof(IsExporting));

        try { await work.ConfigureAwait(false); }
        finally
        {
            lock (gate)
            {
                exporting = null;
                if (!ReferenceEquals(current, session))
                    current.Stop();
            }
            RaiseUI(nameof(IsExporting));
            RefreshTranscriber();
        }
    }

    public void CancelExport()
    {
        lock (gate)
            exporting?.CancelExport();
    }

    SubtitleTranscription GetSession(bool keepSelection = false)
    {
        var stream = player.Audio.Stream;
        var provider = Provider;
        if (player.IsDisposed || !player.CanPlay || stream == null || provider == null)
            throw new InvalidOperationException("Open an audio track and enable a subtitle transcription plugin first.");
        if (!provider.IsModelAvailable)
            throw new InvalidOperationException("Download or select a speech recognition model first.");

        var profile = provider.CaptureProfile();
        bool sameTrack = ReferenceEquals(audio, stream);
        if (sameTrack && session?.UsesProfile(provider, profile) == true)
            return session;

        bool selected = keepSelection && sameTrack && session?.Selected == true;
        ResetSource();
        Volatile.Write(ref error, null);
        RaiseUI(nameof(Error));
        audio = stream;
        bool bufferLive = stream.Demuxer.IsLive && !player.Config.Playback.ZeroLatency && player.Config.Playback.MaxLatency == 0;
        session = new(GetSource(stream), provider, profile, CuesChanged, TranscriptionFailed, bufferLive) { Selected = selected };
        if (selected)
            Present(player.CurTime);
        session.Start();
        if (selected)
            NotifySelectionChanged();
        return session;
    }

    TranscriptionFileAudio.Source GetSource(AudioStream stream)
    {
        var demuxer = stream?.Demuxer;
        string url = TranscriptionFileAudio.GetLocalUrl(demuxer);
        if (url == null)
            return null;

        long duration = demuxer.Duration;
        if (player.Duration > 0)
            duration = Math.Min(duration, player.Duration);

        var demuxerConfig = demuxer.Config.Clone();
        demuxerConfig.AllowInterrupts = demuxerConfig.AllowReadInterrupts = demuxerConfig.AllowTimeouts = true;
        demuxerConfig.ExtraHTTPQueryParamsToUnderlying = demuxerConfig.ExtraHTTPQueryParamsToUnderlying == null
            ? [] : new(demuxerConfig.ExtraHTTPQueryParamsToUnderlying, demuxerConfig.ExtraHTTPQueryParamsToUnderlying.Comparer);
        demuxerConfig.ExcludeInterruptFmts = demuxerConfig.ExcludeInterruptFmts == null ? [] : [.. demuxerConfig.ExcludeInterruptFmts];
        var audioConfig = player.Config.Audio;
        return new(url, demuxerConfig, stream.StreamIndex, duration, demuxer.Type,
            audioConfig.Codec, new Dictionary<string, string>(audioConfig.CodecOpt), audioConfig.MaxErrors);
    }

    internal void Present(long timestamp)
    {
        var current = session;
        if (current?.Selected != true)
            return;
        bool textChanged = current.Present(timestamp - player.Audio.Delay);
        bool translationChanged = PresentTranslation(current);
        if (textChanged || translationChanged)
            player.Subtitles.NotifyGeneratedText();
    }

    internal void PresentTranslation()
    {
        if (session is { Selected: true } current && PresentTranslation(current))
            player.Subtitles.NotifyTranslatedText();
    }

    bool PresentTranslation(SubtitleTranscription current)
    {
        var translation = player.Subtitles.Translation;
        if (!translation.IsSelected)
            return false;
        var (position, cue) = current.Presentation;
        return translation.PresentGenerated(position, cue);
    }

    internal void Seek(long timestamp)
    {
        player.Subtitles.Translation.Flush(generated: true);
        if (session?.Live == null)
        {
            Present(timestamp);
            player.Subtitles.QueueActiveTranslations();
            QueueUpcomingTranslations();
        }
    }

    internal unsafe void Enqueue(AudioStream stream, AVFrame* frame, long timestamp)
    {
        var current = session;
        if (current?.Selected == true && ReferenceEquals(stream, audio))
            current.Live?.Enqueue(frame, timestamp);
    }

    internal void DrainLive() => session?.Live?.Drain();

    void SetLiveBuffer(long duration)
    {
        player.VideoDemuxer.SetCaptionBufferDuration(duration);
        player.AudioDemuxer.SetCaptionBufferDuration(duration);
    }

    // Called before the playback clock starts. Decoding continues while A/V waits together.
    internal void WaitForLiveLead(long timestamp, Func<bool> canWait)
    {
        var current = session;
        if (current is not { Selected: true, Live.Buffered: true })
            return;

        Present(timestamp);
        long start = timestamp - player.Audio.Delay;
        long lead = LiveLead;
        var decoder = player.AudioDecoder;
        bool requestedWindow = false;
        // The first window can also pay for model loading and GPU shader setup.
        long until = Environment.TickCount64 + (current.HasProcessedLiveAudio ? LiveBufferTimeoutMs : LiveStartupTimeoutMs);
        while (current.Selected && canWait() && decoder.IsRunning &&
            Environment.TickCount64 < until && !current.HasLiveLead(start, lead))
        {
            long capturedThrough = current.Live.CapturedThrough;
            if (!requestedWindow && decoder.Status == MediaFramework.Status.QueueFull && capturedThrough < start + lead)
            {
                // A slow playback rate can fill the output queue before six seconds of source audio arrive.
                if (capturedThrough < start + TimeSpan.TicksPerSecond)
                    return;

                lead = capturedThrough - start;
                current.Live.RequestWindow();
                requestedWindow = true;
            }
            Thread.Sleep(20);
        }
    }

    internal void ResetLive()
    {
        var current = session;
        if (current is { Selected: true, Live: not null })
            player.Subtitles.Translation.Flush(generated: true);
        if (current?.ResetLive() == true && current.Selected)
            player.Subtitles.NotifyGeneratedText();
    }

    internal void AudioChanged()
    {
        if (!ReferenceEquals(audio, player.Audio.Stream))
            ResetSource();
    }

    internal void ResetSource()
    {
        bool selected;
        lock (gate)
        {
            var previous = session;
            if (previous == null)
                return;

            session = null;
            audio = null;
            selected = previous.Selected;
            previous.Selected = false;
            if (previous.Live?.Buffered == true)
                SetLiveBuffer(0);
            if (ReferenceEquals(previous, exporting))
                previous.Wake();
            else
                previous.Stop();
        }
        if (selected)
            NotifySelectionChanged();
        RefreshTranscriber();
    }

    internal void Dispose()
    {
        ResetSource();
        lock (gate)
            exporting?.Stop();
    }

    void CuesChanged(SubtitleTranscription source)
    {
        if (!ReferenceEquals(source, session) && !ReferenceEquals(source, Volatile.Read(ref exporting)))
            return;

        RefreshTranscriber();
        if (ReferenceEquals(source, session) && source.Selected)
        {
            QueueUpcomingTranslations();
            if (!player.IsPlaying)
            {
                bool changed = source.Refresh();
                if (PresentTranslation(source) || changed)
                    player.Subtitles.NotifyGeneratedText();
            }
        }
    }

    internal void QueueUpcomingTranslations()
    {
        var translation = player.Subtitles.Translation;
        if (translation.IsSelected && session is { Selected: true } current)
            foreach (var cue in current.UpcomingCues())
                translation.PrefetchGenerated(cue);
    }

    void RefreshTranscriber()
    {
        var current = ActiveTranscriber;
        if (Interlocked.Exchange(ref lastTranscriber, current) != current)
            RaiseUI(nameof(ActiveTranscriber));
    }

    void TranscriptionFailed(SubtitleTranscription source, Exception failure)
    {
        lock (gate)
        {
            if (!ReferenceEquals(source, session))
                return;
            Volatile.Write(ref error, failure.Message);
            ResetSource();
        }
        player.Log.Warn($"Subtitle transcription failed: {failure.Message}");
        RaiseUI(nameof(Error));
    }

    void NotifySelectionChanged()
    {
        RaiseUI(nameof(IsSelected));
        player.Subtitles.NotifyGeneratedSelection();
        player.Renderer?.RenderRequest();
    }

    sealed class ExportReporter(GeneratedSubtitles owner, IProgress<double> progress) : IProgress<double>
    {
        public void Report(double value)
        {
            int percent = (int)(value * 100);
            if (Interlocked.Exchange(ref owner.exportProgress, percent) != percent)
                owner.RaiseUI(nameof(ExportProgress));
            progress?.Report(value);
        }
    }
}
