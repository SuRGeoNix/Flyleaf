using System.Linq;
using System.Threading.Channels;

using FlyleafLib.MediaFramework.MediaFrame;
using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.MediaFramework.MediaSubtitles;
using FlyleafLib.Plugins;

namespace FlyleafLib.MediaPlayer;

/// <summary>Translates the selected subtitle source without blocking decoding or playback.</summary>
public sealed partial class TranslatedSubtitles : NotifyPropertyChanged
{
    const long ReadAheadLead = 35 * TimeSpan.TicksPerSecond;
    const long NetworkReadAheadLead = 15 * TimeSpan.TicksPerSecond;
    const long SeekPreroll = 5 * TimeSpan.TicksPerSecond;
    readonly Player player;
    readonly SemaphoreSlim inference = new(1, 1);
    TranslationWork work;
    string error;
    int downloading;
    sealed record LanguageSelection(object Track, string From, string To);
    LanguageSelection preferredLanguages;

    internal TranslatedSubtitles(Player player) => this.player = player;

    ISubtitleTranslator Provider => player.decoder.GetSubtitleTranslator();

    public bool IsAvailable => Provider != null;
    public bool CanTranslate => IsAvailable && (player.GeneratedSubtitles.IsSelected ||
        player.Subtitles.isOpened && player.decoder.SubtitlesStream is { IsBitmap: false });
    public bool IsModelAvailable => Provider?.IsModelAvailable == true;
    public bool IsDownloading => Volatile.Read(ref downloading) != 0;
    public bool IsSelected => Current != null;
    public string Error => Volatile.Read(ref error);
    public string ModelName => Provider?.ModelName;
    public long DownloadBytes => Provider?.DownloadBytes ?? 0;
    public IReadOnlyList<SubtitleTranslationLanguage> Languages => Provider?.Languages ?? [];
    public string SourceLanguage => Current?.SourceLanguage;
    public string TargetLanguage => Current?.TargetLanguage;

    internal object Source => player.GeneratedSubtitles.IsSelected ? player.Audio.Stream : player.decoder.SubtitlesStream;
    TranslationWork Current
    {
        get
        {
            var current = Volatile.Read(ref work);
            return current != null && current.Generated == player.GeneratedSubtitles.IsSelected &&
                ReferenceEquals(current.Source, Source) ? current : null;
        }
    }

    public string SuggestedSourceLanguage
    {
        get
        {
            if (PreferredLanguages is { } preferred)
                return preferred.From;
            if (player.GeneratedSubtitles.IsSelected)
                return null;
            var stream = player.decoder.SubtitlesStream;
            Language language = (stream?.ExternalStream as ExternalSubtitlesStream)?.Language;
            if (language?.Culture == null)
                language = stream?.Language;
            return language?.Culture?.TwoLetterISOLanguageName;
        }
    }

    LanguageSelection PreferredLanguages => Volatile.Read(ref preferredLanguages) is { } preferred &&
        ReferenceEquals(preferred.Track, Source) ? preferred : null;

    public string SuggestedTargetLanguage => PreferredLanguages?.To;

    public Task DownloadModelAsync(IProgress<double> progress = null, CancellationToken cancellationToken = default)
        => DownloadModelAsync(Provider ?? throw new InvalidOperationException("No subtitle translator is available."), progress, cancellationToken);

    /// <summary>Installs the model for a specific installed subtitle translator.</summary>
    public Task DownloadPluginModelAsync(string pluginName, IProgress<double> progress = null, CancellationToken cancellationToken = default)
        => DownloadModelAsync(player.decoder.Plugins.GetValueOrDefault(pluginName) as ISubtitleTranslator
            ?? throw new ArgumentException("The selected subtitle translator is unavailable.", nameof(pluginName)), progress, cancellationToken);

    async Task DownloadModelAsync(ISubtitleTranslator provider, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref downloading, 1) != 0)
            return;

        RaiseUI(nameof(IsDownloading));
        try { await provider.DownloadModelAsync(progress, cancellationToken).ConfigureAwait(false); }
        finally
        {
            Interlocked.Exchange(ref downloading, 0);
            RaiseUI(nameof(IsDownloading));
            RaiseUI(nameof(IsModelAvailable));
        }
    }

    /// <summary>Starts background translation of the current text subtitle or generated caption source.</summary>
    public void Start(string sourceLanguage, string targetLanguage)
    {
        lock (operationGate)
        {
            if (IsExporting)
                throw new InvalidOperationException("Finish or cancel the translated subtitle export first.");
            StartPlayback(sourceLanguage, targetLanguage);
            if (Current is { } current)
                Volatile.Write(ref preferredLanguages, new(current.Source, sourceLanguage, targetLanguage));
        }
    }

    void StartPlayback(string sourceLanguage, string targetLanguage)
    {
        var provider = Provider;
        if (player.IsDisposed || provider == null || !CanTranslate || Source is not { } source)
            throw new InvalidOperationException("Open a text subtitle track or start generated captions first.");
        ValidateLanguages(provider, sourceLanguage, targetLanguage);

        bool generated = player.GeneratedSubtitles.IsSelected;
        bool external = source is SubtitlesStream && !player.SubtitlesDecoder.OnVideoDemuxer
            && !player.SubtitlesDecoder.HasLyrics;
        var readAhead = !generated && !external && !player.SubtitlesDecoder.HasLyrics && !player.IsLive
            ? SubtitleFileReadAhead.Capture(source as SubtitlesStream, player.decoder)
            : null;
        var next = new TranslationWork(source, generated, external, sourceLanguage, targetLanguage);
        Interlocked.Exchange(ref work, next)?.Cancel();
        Volatile.Write(ref error, null);
        NotifyChanged();
        player.Subtitles.QueueActiveTranslations();
        if (next.Generated)
            player.GeneratedSubtitles.QueueUpcomingTranslations();
        else
            foreach (var frame in player.SubtitlesDecoder.Frames)
                Decoded(frame);

        var token = next.Token;
        if (readAhead != null)
        {
            next.EnableReadAhead(readAhead.IsNetwork);
            _ = Task.Run(() => ReadAheadAsync(next, readAhead, token));
        }
        else if (external && !player.IsLive)
            next.EnableReadAhead(network: false);
        _ = Task.Run(() => TranslateAsync(provider, next));
    }

    static void ValidateLanguages(ISubtitleTranslator provider, string sourceLanguage, string targetLanguage)
    {
        if (!provider.IsModelAvailable)
            throw new InvalidOperationException("Download the translation model first.");
        if (sourceLanguage == targetLanguage || !provider.Languages.Any(language => language.Code == sourceLanguage) ||
            !provider.Languages.Any(language => language.Code == targetLanguage))
            throw new ArgumentException("Choose two different supported languages.");
    }

    // Let a seekable input build a short lead while playback buffers.
    // A slow model or a failed reader must never keep video waiting indefinitely.
    internal void WaitForReadAhead(long timestamp, Func<bool> canWait)
    {
        var current = Current;
        if (current == null || player.IsLive || !current.BeginWarmup(out int budget))
            return;

        long position = timestamp - player.Subtitles.Delay;
        if (current.Present(position, null, MinimumMediaTicks, player.Speed, advancing: false))
            player.Subtitles.NotifyTranslatedText();
        long until = Environment.TickCount64 + budget;
        while (Environment.TickCount64 < until && ReferenceEquals(current, Current) && canWait())
        {
            if (current.External && player.SubtitlesDecoder.Status == MediaFramework.Status.Ended)
                current.AdvanceReadAhead(long.MaxValue, position, current.Revision);
            if (current.HasLead(position, 3 * TimeSpan.TicksPerSecond))
                break;
            Thread.Sleep(20);
        }
    }

    async Task ReadAheadAsync(TranslationWork current, SubtitleFileReadAhead.Source source, CancellationToken token)
    {
        const long NetworkBurstBytes = 32L * 1024 * 1024;
        const long NetworkBytesPerSecond = 2L * 1024 * 1024;
        long lead = source.IsNetwork ? NetworkReadAheadLead : ReadAheadLead;
        SubtitleFileReadAhead reader = null;
        long closedBytes = 0;
        void CloseReader()
        {
            if (reader == null)
                return;
            closedBytes += reader.BytesRead;
            reader.Dispose();
            reader = null;
        }

        try
        {
            TranscriptionCue? next = null;
            int revision = -1;
            int retryDelay = 0;
            CancellationToken requestToken = default;
            bool needsSeek = true;
            bool ended = false;
            long previousPosition = NoTs, played = 0;
            while (!token.IsCancellationRequested)
            {
                long position = Volatile.Read(ref player.curTime) - player.Subtitles.Delay;
                bool newRevision = revision != current.Revision;
                if (newRevision)
                {
                    if (!current.TryRenewReadAheadRequest(out revision, out requestToken))
                        break;
                    needsSeek = true;
                    retryDelay = 0;
                }
                if (!newRevision && previousPosition != NoTs && position > previousPosition && position - previousPosition <= TimeSpan.TicksPerSecond)
                    played += position - previousPosition;
                previousPosition = position;
                long byteLimit = source.IsNetwork
                    ? NetworkBurstBytes + played / TimeSpan.TicksPerSecond * NetworkBytesPerSecond - closedBytes
                    : long.MaxValue;

                try
                {
                    if ((needsSeek || reader == null) && (reader != null || byteLimit > 0))
                    {
                        if (source.IsNetwork)
                        {
                            await Task.Delay(Math.Max(150, retryDelay), requestToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                            if (requestToken.IsCancellationRequested || player.HasQueuedSeek)
                                continue;
                            position = previousPosition = Volatile.Read(ref player.curTime) - player.Subtitles.Delay;
                        }
                        reader ??= new SubtitleFileReadAhead(source, requestToken);
                        reader.Seek(position, requestToken);
                        needsSeek = false;
                        next = null;
                        ended = false;
                    }
                    if (reader != null && !ended)
                    {
                        if (next == null)
                        {
                            next = reader.ReadBounded(requestToken, byteLimit, out bool atLimit);
                            if (atLimit)
                            {
                                await Task.Delay(100, requestToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                                continue;
                            }
                            retryDelay = 0;
                        }
                        if (current.Revision != revision)
                            continue;
                        ended = next == null;
                        if (next is { } expired && expired.End <= position - SeekPreroll)
                        {
                            next = null;
                            continue;
                        }
                        current.AdvanceReadAhead(next?.Start ?? long.MaxValue, position, revision);
                        if (next is { } cue && cue.Start <= position + lead)
                        {
                            bool accepted = current.RequestAhead(cue, position, revision, out bool displayChanged);
                            if (displayChanged && ReferenceEquals(current, Current))
                                player.Subtitles.NotifyTranslatedText();
                            if (accepted)
                            {
                                next = null;
                                continue;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
                {
                    // FFmpeg can retain interrupted HTTP state. Reopen after cancelling active I/O.
                    CloseReader();
                    continue;
                }
                catch (TimeoutException ex) when (source.IsNetwork)
                {
                    CloseReader();
                    retryDelay = retryDelay == 0 ? 500 : Math.Min(4000, retryDelay * 2);
                    player.Log.Warn($"Subtitle read-ahead will retry: {ex.Message}");
                    continue;
                }
                await Task.Delay(100, requestToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { player.Log.Warn($"Subtitle read-ahead unavailable: {ex.Message}"); }
        finally
        {
            current.DisableReadAhead();
            CloseReader();
        }
    }

    public void Stop()
    {
        lock (operationGate)
        {
            if (export != null)
                export.Resume = null;
            StopPlayback();
        }
    }

    void StopPlayback()
    {
        if (Interlocked.Exchange(ref work, null) is not { } previous)
            return;
        previous.Cancel();
        NotifyChanged();
    }

    internal void SourceChanged()
    {
        var previous = Volatile.Read(ref work);
        if (previous != null && !ReferenceEquals(previous, Current) &&
            ReferenceEquals(Interlocked.CompareExchange(ref work, null, previous), previous))
        {
            previous.Cancel();
            NotifyChanged();
        }
    }

    async Task TranslateAsync(ISubtitleTranslator provider, TranslationWork current)
    {
        try
        {
            var token = current.Token;
            await inference.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var translator = provider.Open(current.SourceLanguage, current.TargetLanguage);
                while (await current.Wake.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    current.Wake.Reader.TryRead(out _);
                    while (current.TakeNext(out var cueToken) is { } cue)
                    {
                        token.ThrowIfCancellationRequested();
                        string result = null;
                        try { result = translator.Translate(cue.Text, cueToken); }
                        catch (OperationCanceledException) when (cueToken.IsCancellationRequested && !token.IsCancellationRequested) { }
                        if (current.Complete(cue.Text, result) && ReferenceEquals(current, Current))
                            player.Subtitles.NotifyTranslatedText();
                    }
                }
            }
            finally { inference.Release(); }
        }
        catch (OperationCanceledException) when (current.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref work, null, current), current))
            {
                player.Log.Warn($"Subtitle translation failed: {ex.Message}");
                Volatile.Write(ref error, ex.Message);
                NotifyChanged();
            }
        }
        finally { current.Dispose(); }
    }

    void NotifyChanged()
    {
        RaiseUI(nameof(IsSelected));
        RaiseUI(nameof(SourceLanguage));
        RaiseUI(nameof(TargetLanguage));
        RaiseUI(nameof(Error));
        player.Subtitles.NotifyTranslatedText();
    }

    long MinimumMediaTicks => (long)(player.Config.Subtitles.TranslationMinimumDisplayMilliseconds *
        TimeSpan.TicksPerMillisecond * Math.Abs(player.Speed));

    internal long ExternalBufferDuration() => Current is { External: true } ? ReadAheadLead : 0;

    internal long ExternalDecodeThrough()
        => Current is { External: true } ? Volatile.Read(ref player.curTime) + ReadAheadLead : NoTs;

    TranscriptionCue ToCue(SubtitlesFrame frame)
        => frame.ToTranslationCue(-player.Subtitles.Delay);

    internal void Decoded(SubtitlesFrame frame)
    {
        if (Current is { Generated: false } current)
        {
            var cue = ToCue(frame);
            if (current.External || player.SubtitlesDecoder.SmoothWebVttRollup)
            {
                int revision = current.Revision;
                long position = Volatile.Read(ref player.curTime) - player.Subtitles.Delay;
                current.AdvanceReadAhead(cue.Start, position, revision);
                current.RequestAhead(cue, position, revision, out bool displayChanged);
                if (displayChanged && ReferenceEquals(current, Current))
                    player.Subtitles.NotifyTranslatedText();
            }
            else
                current.Request(cue);
        }
    }

    internal void PrefetchGenerated(TranscriptionCue cue)
    {
        if (Current is { Generated: true } current)
            current.Request(cue);
    }

    internal bool PresentGenerated(long position, TranscriptionCue cue)
        => Current is { Generated: true } current && current.Present(position, cue.Text == null ? [] : [cue],
            MinimumMediaTicks, player.Speed, player.IsPlaying);

    internal bool PresentLyrics(long timestamp, TranscriptionCue cue)
        => Current is { Generated: false } current && current.Present(timestamp - player.Subtitles.Delay,
            cue.Text == null ? [] : [cue], MinimumMediaTicks, player.Speed, player.IsPlaying);

    internal bool Present(long timestamp, IEnumerable<SubtitlesFrame> decoded)
        => Current is { Generated: false } current && current.Present(timestamp - player.Subtitles.Delay, decoded?.Select(ToCue),
            MinimumMediaTicks, player.Speed, player.IsPlaying);

    internal string GetText() => Current?.GetText();

    // An empty string represents a selected translation whose current cue is still pending.
    internal string GetDisplayText() => Current is { } current ? current.GetText() ?? "" : null;

    internal void Flush(bool generated)
    {
        if (Current is { } current && current.Generated == generated)
            current.ClearPending();
    }

    internal void OnSeekRequested() => Current?.ClearPending(onlyNetworkReadAhead: true);

    sealed class TranslationWork(object source, bool generated, bool external, string from, string to) : IDisposable
    {
        const int LookAhead = 64;
        const int MaxTimelineCues = 256;
        const int MaxCache = 1024;
        readonly object gate = new();
        readonly List<TranscriptionCue> pending = [];
        readonly Dictionary<string, string> cache = new(StringComparer.Ordinal);
        readonly Queue<string> cacheOrder = [];
        readonly List<TranscriptionCue> aheadCues = [];
        readonly HashSet<TranscriptionCue> displayed = [];
        readonly CancellationTokenSource cancellation = new();
        CancellationTokenSource cueCancellation;
        CancellationTokenSource readAheadCancellation;
        TranscriptionCue[] active = [];
        TranscriptionCue[] decoded = [];
        long presentedPosition = NoTs, minimumMediaTicks;
        double playbackSpeed = 1;
        bool advancing;
        string translatedText;
        TranscriptionCue translating;
        long inferenceStarted;
        double averageMilliseconds = 300;
        bool disposed;
        int revision;
        int warmupRevision = -1;
        long readThrough = NoTs;
        bool readAheadEnabled, network;

        internal object Source => source;
        internal bool Generated => generated;
        internal bool External => external;
        internal string SourceLanguage => from;
        internal string TargetLanguage => to;
        internal CancellationToken Token => cancellation.Token;
        internal int Revision => Volatile.Read(ref revision);
        internal Channel<bool> Wake { get; } = Channel.CreateBounded<bool>(1);

        internal void EnableReadAhead(bool network)
        {
            lock (gate)
            {
                this.network = network;
                readAheadEnabled = true;
            }
        }

        internal void DisableReadAhead()
        {
            lock (gate)
            {
                readAheadEnabled = false;
                readAheadCancellation?.Dispose();
                readAheadCancellation = null;
            }
        }

        internal bool TryRenewReadAheadRequest(out int currentRevision, out CancellationToken token)
        {
            lock (gate)
            {
                currentRevision = revision;
                token = default;
                if (disposed || cancellation.IsCancellationRequested)
                    return false;
                readAheadCancellation?.Dispose();
                readAheadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                token = readAheadCancellation.Token;
                return true;
            }
        }

        internal bool BeginWarmup(out int budget)
        {
            lock (gate)
            {
                bool first = warmupRevision == -1;
                budget = network ? (first ? 3000 : 1000) : (first ? 6000 : 3000);
                if (!readAheadEnabled || warmupRevision == revision)
                    return false;
                warmupRevision = revision;
                return true;
            }
        }

        internal bool HasLead(long position, long lead)
        {
            lock (gate)
            {
                if (!readAheadEnabled || revision != warmupRevision)
                    return true;
                long end = position + lead;
                return readThrough > end && aheadCues.All(cue => cue.Start > end ||
                    !HasViewingTime(cue, position) || cache.ContainsKey(cue.Text));
            }
        }

        internal void AdvanceReadAhead(long through, long position, int expectedRevision)
        {
            lock (gate)
            {
                if (revision != expectedRevision) return;
                readThrough = Math.Max(through, readThrough);
                aheadCues.RemoveAll(cue => cue.End < position - SeekPreroll);
            }
        }

        internal bool RequestAhead(TranscriptionCue cue, long position, int expectedRevision, out bool displayChanged)
        {
            lock (gate)
            {
                displayChanged = false;
                if (disposed || revision != expectedRevision)
                    return false;
                if (!Normalize(ref cue))
                    return true;

                // A short WebVTT handoff updates the preceding cue after it has already been queued.
                int existing = aheadCues.FindIndex(previous => previous.Start == cue.Start && previous.Text == cue.Text);
                if (existing >= 0)
                    cue = ExtendCue(existing, cue);
                else
                {
                    if (aheadCues.Count >= MaxTimelineCues) return false;
                    aheadCues.Add(cue);
                }
                if (IsActive(cue))
                    displayChanged = UpdatePresentedCues();

                // Preserve preroll for a keyframe seek that lands before its requested position.
                return cue.End <= position || Enqueue(cue);
            }
        }

        TranscriptionCue ExtendCue(int index, TranscriptionCue cue)
        {
            var previous = aheadCues[index];
            if (cue.End <= previous.End)
                return previous;
            aheadCues[index] = cue;
            pending.Remove(previous);
            if (displayed.Remove(previous))
                displayed.Add(cue);
            if (translating == previous)
                translating = cue;
            return cue;
        }

        internal void Request(TranscriptionCue cue)
        {
            if (!Normalize(ref cue)) return;
            lock (gate)
                if (!disposed)
                    Enqueue(cue);
        }

        static bool Normalize(ref TranscriptionCue cue)
        {
            if (string.IsNullOrWhiteSpace(cue.Text) || cue.End <= cue.Start)
                return false;
            cue = cue with { Text = cue.Text.Trim() };
            return true;
        }

        bool HasViewingTime(TranscriptionCue cue, long position)
            => cue.End > position && cue.End - Math.Max(cue.Start, position) >= minimumMediaTicks;

        bool IsActive(TranscriptionCue cue) => cue.Start <= presentedPosition && presentedPosition < cue.End;

        bool Enqueue(TranscriptionCue cue)
        {
            if (!HasViewingTime(cue, presentedPosition) || cache.ContainsKey(cue.Text) || pending.Contains(cue) ||
                cue == translating && cueCancellation is { IsCancellationRequested: false })
                return true;

            DiscardExpired();
            if (pending.Count >= LookAhead)
            {
                int latest = 0;
                for (int i = 1; i < pending.Count; i++)
                    if (pending[i].End > pending[latest].End)
                        latest = i;
                if (cue.End >= pending[latest].End)
                    return false;
                pending.RemoveAt(latest);
            }
            pending.Add(cue);
            Wake.Writer.TryWrite(true);
            return true;
        }

        void DiscardExpired() => pending.RemoveAll(cue =>
            !HasViewingTime(cue, presentedPosition) || cache.ContainsKey(cue.Text));

        internal bool Present(long position, IEnumerable<TranscriptionCue> decodedCues, long minimumTicks, double speed, bool advancing)
        {
            lock (gate)
            {
                if (disposed) return false;
                presentedPosition = position;
                bool settingsChanged = minimumMediaTicks != minimumTicks;
                minimumMediaTicks = minimumTicks;
                playbackSpeed = Math.Max(0.01, Math.Abs(speed));
                this.advancing = advancing;
                if (decodedCues != null)
                {
                    var cues = new List<TranscriptionCue>();
                    foreach (var item in decodedCues)
                    {
                        var cue = item;
                        if (Normalize(ref cue))
                            cues.Add(cue);
                    }
                    decoded = cues.ToArray();
                }
                bool changed = UpdatePresentedCues(settingsChanged);
                CancelOverdue();
                return changed;
            }
        }

        bool UpdatePresentedCues(bool settingsChanged = false)
        {
            // The read-ahead timeline can supply cues that the playback decoder skipped during a seek.
            var timed = aheadCues.Where(IsActive).ToArray();
            var cues = timed.Concat(decoded.Where(cue => IsActive(cue) &&
                !timed.Any(ahead => ahead.Text == cue.Text && ahead.Start <= cue.Start && ahead.End >= cue.End)))
                .OrderBy(cue => cue.Start).ToArray();
            if (!settingsChanged && active.AsSpan().SequenceEqual(cues))
                return false;
            active = cues;
            displayed.RemoveWhere(cue => !active.Contains(cue));
            foreach (var cue in active)
                Enqueue(cue);
            return UpdateText();
        }

        double TimeToDeadline(TranscriptionCue cue)
            => (cue.End - (double)presentedPosition - minimumMediaTicks) / (TimeSpan.TicksPerMillisecond * playbackSpeed);

        void CancelOverdue()
        {
            if (!advancing || cueCancellation is not { IsCancellationRequested: false } ||
                HasViewingTime(translating, presentedPosition))
                return;

            DiscardExpired();
            // The same text can still be useful for a later occurrence in the current window.
            if (pending.Any(cue => cue.Text == translating.Text))
                return;
            if (pending.Any(cue => TimeToDeadline(cue) >= averageMilliseconds))
                cueCancellation.Cancel();
        }

        internal void ClearPending(bool onlyNetworkReadAhead = false)
        {
            lock (gate)
            {
                if (disposed || (onlyNetworkReadAhead && (!network || !readAheadEnabled)))
                    return;
                active = [];
                decoded = [];
                displayed.Clear();
                presentedPosition = NoTs;
                Volatile.Write(ref translatedText, null);
                pending.Clear();
                aheadCues.Clear();
                readThrough = NoTs;
                Interlocked.Increment(ref revision);
                readAheadCancellation?.Cancel();
                cueCancellation?.Cancel();
            }
        }

        internal TranscriptionCue? TakeNext(out CancellationToken cueToken)
        {
            lock (gate)
            {
                cueToken = default;
                if (disposed) return null;
                DiscardExpired();
                int earliest = -1, earliestUseful = -1;
                for (int i = 0; i < pending.Count; i++)
                {
                    var cue = pending[i];
                    if (earliest < 0 || cue.End < pending[earliest].End)
                        earliest = i;
                    if ((!advancing || TimeToDeadline(cue) >= averageMilliseconds) &&
                        (earliestUseful < 0 || cue.End < pending[earliestUseful].End))
                        earliestUseful = i;
                }
                int index = earliestUseful >= 0 ? earliestUseful : earliest;
                if (index < 0) return null;

                translating = pending[index];
                pending.RemoveAt(index);
                cueCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                cueToken = cueCancellation.Token;
                inferenceStarted = Environment.TickCount64;
                return translating;
            }
        }

        internal bool Complete(string text, string translation)
        {
            lock (gate)
            {
                bool canceled = cueCancellation.IsCancellationRequested;
                cueCancellation.Dispose();
                cueCancellation = null;
                translating = default;
                if (disposed || canceled) return false;
                averageMilliseconds = 0.8 * averageMilliseconds + 0.2 * (Environment.TickCount64 - inferenceStarted);
                cache[text] = translation;
                cacheOrder.Enqueue(text);
                if (cacheOrder.Count > MaxCache)
                    cache.Remove(cacheOrder.Dequeue());
                return UpdateText();
            }
        }

        internal string GetText() => Volatile.Read(ref translatedText);

        bool UpdateText()
        {
            List<string> ready = null;
            foreach (var cue in active)
            {
                if (!cache.TryGetValue(cue.Text, out var text) || string.IsNullOrWhiteSpace(text))
                    continue;
                if (!displayed.Contains(cue) && !HasViewingTime(cue, presentedPosition))
                    continue;
                displayed.Add(cue);
                (ready ??= []).Add(text);
            }

            var value = ready == null ? null : string.Join("\n", ready);
            if (translatedText == value) return false;
            Volatile.Write(ref translatedText, value);
            return true;
        }

        internal void Cancel()
        {
            lock (gate)
                if (!disposed)
                    cancellation.Cancel();
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                cancellation.Cancel();
                cueCancellation?.Dispose();
                cancellation.Dispose();
                Wake.Writer.TryComplete();
            }
        }
    }
}
