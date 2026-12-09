using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using FlyleafLib.MediaFramework.MediaContext;
using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaPlaylist;
using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.MediaPlayer;

namespace Flyleaf.Controls.WPF;

internal sealed class FlyleafSeekPreview
{
    const int CacheCapacity = 40, CacheByteLimit = 12 * 1024 * 1024;
    const int NetworkOpenMilliseconds = 40_000, NetworkFrameMilliseconds = 3_000, NetworkFailureLimit = 3;
    const long MinimumLiveWindow = 45 * TimeSpan.TicksPerSecond;

    // FlyleafME can also run with FlyleafLib versions that predate preview warm-up.
    static readonly Func<DecoderContext, int, IDisposable>? enableWarmup = typeof(DecoderContext)
        .GetMethod(nameof(DecoderContext.EnableVideoPreviewWarmup), [typeof(int)])
        ?.CreateDelegate<Func<DecoderContext, int, IDisposable>>();
    static readonly Func<DecoderContext, VideoStream, bool, CancellationToken, Task<DecoderContext?>>? takeWarmup = typeof(DecoderContext)
        .GetMethod(nameof(DecoderContext.TakeWarmedVideoPreviewAsync), [typeof(VideoStream), typeof(bool), typeof(CancellationToken)])
        ?.CreateDelegate<Func<DecoderContext, VideoStream, bool, CancellationToken, Task<DecoderContext?>>>();
    static readonly Action<DecoderContext, VideoStream>? discardWarmup = typeof(DecoderContext)
        .GetMethod(nameof(DecoderContext.DiscardWarmedVideoPreview), [typeof(VideoStream)])
        ?.CreateDelegate<Action<DecoderContext, VideoStream>>();
    static readonly Func<DecoderContext, int, bool, CancellationToken, bool>? selectPreviewStream = typeof(DecoderContext)
        .GetMethod(nameof(DecoderContext.TrySelectVideoPreviewStream), [typeof(int), typeof(bool), typeof(CancellationToken)])
        ?.CreateDelegate<Func<DecoderContext, int, bool, CancellationToken, bool>>();

    sealed record Source(DemuxerInput Input, DemuxerInput? SmallerInput, InputType Type,
        DecoderContext Playback, VideoStream Stream, Config.DemuxerConfig DemuxerConfig, Demuxer? LiveDemuxer)
    {
        internal long Duration { get; } = Stream.Demuxer.Duration;
        // The demuxer rebuilds this map on input open and keeps it across track switches.
        internal Dictionary<int, StreamBase> InputStreams { get; } = Stream.Demuxer.AVStreamToStream;
    }
    readonly record struct FrameKey(bool Accurate, long Bucket, (uint Width, uint Height) Size);
    readonly record struct FrameRequest(FrameKey Key, long Time);

    readonly DispatcherTimer timer;
    readonly Action<BitmapSource?> showImage;
    readonly Dictionary<FrameKey, BitmapSource> cache = [];
    readonly Queue<FrameKey> cacheOrder = new();
    PlaylistItem? trackedItem;
    VideoStream? trackedStream;
    Source? source, decoderSource;
    DecoderContext? decoder;
    CancellationTokenSource? operation;
    FrameRequest? latest;
    FrameKey? attempted;
    long? shownTime;
    long nextRequestAt, settleAt;
    int failures, cacheBytes;
    bool busy, unavailable;

    internal FlyleafSeekPreview(Dispatcher dispatcher, Action<BitmapSource?> showImage)
    {
        this.showImage = showImage;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
        timer.Tick += Process;
    }

    internal static IDisposable? EnableWarmup(DecoderContext playback)
        => enableWarmup?.Invoke(playback, NetworkOpenMilliseconds);

    internal void UpdateSource(Player? player, FlyleafSeekPreviewInputTypes types = FlyleafSeekPreviewInputTypes.None)
    {
        if (player is not { CanPlay: true, IsDisposed: false, Status: not Status.Opening } ||
            types == FlyleafSeekPreviewInputTypes.None)
            player = null;
        var item = player?.Playlist.Selected;
        var stream = player?.Video.Stream;
        bool live = player?.IsLive == true || stream?.Demuxer.IsLive == true;
        if (live && (stream?.Demuxer.IsHLSLive != true || !types.HasFlag(FlyleafSeekPreviewInputTypes.Live)))
            stream = null;
        if (ReferenceEquals(trackedItem, item) && ReferenceEquals(trackedStream, stream))
            return;

        operation?.Cancel();
        trackedItem = item;
        trackedStream = stream;
        source = player != null && item != null && stream != null ? CaptureSource(player, item, stream, types, live) : null;
        latest = null;
        attempted = null;
        unavailable = false;
        failures = 0;
        nextRequestAt = 0;
        cache.Clear();
        cacheOrder.Clear();
        cacheBytes = 0;
        Publish(null);
        Schedule();
    }

    internal void Request(long time, long timelineDuration, bool accurate, (uint Width, uint Height) size)
    {
        if (source == null || unavailable)
            return;

        bool live = source.LiveDemuxer != null;
        bool local = source.Type == InputType.File;
        FrameKey key;
        if (source.LiveDemuxer is { } demuxer)
        {
            if (demuxer.GetHLSLiveSegment(time, MinimumLiveWindow, timelineDuration) is not long segment)
            {
                if (latest != null || shownTime != null)
                    Hide(interrupt: true);
                return;
            }

            accurate = false;
            time = segment;
            key = new(false, segment, size);
            if (latest?.Key == key)
                return;
        }
        else
        {
            long bucketSize = TimeSpan.TicksPerMillisecond * (accurate ? 1L : local ? 750L : 1500L);
            key = new(accurate, time / bucketSize, size);
        }
        var now = Environment.TickCount64;
        if (latest == null || (accurate && latest.Value.Key != key))
            settleAt = now + (accurate ? 170 : 100);
        latest = new(key, time);

        if (cache.TryGetValue(key, out var image))
            Publish(image, time);
        else if (shownTime is long previous && (live ? previous != time : !IsNearby(source, previous, time)))
            Publish(null);

        Schedule();
    }

    internal void Hide(bool interrupt = false)
    {
        latest = null;
        attempted = null;
        if (source is { Type: not InputType.File })
            failures = 0;
        if (interrupt)
            operation?.Cancel();
        Publish(null);
        Schedule();
    }

    void Publish(BitmapSource? image, long? time = null)
    {
        shownTime = time;
        showImage(image);
    }

    static bool IsNearby(Source source, long previous, long current)
        => Math.Abs(previous - current) <= Math.Max(3 * TimeSpan.TicksPerSecond, source.Duration / 80);

    bool HasRequest => !unavailable && latest is { } request && attempted != request.Key &&
        !cache.ContainsKey(request.Key) && (source?.Type == InputType.File || failures < NetworkFailureLimit);

    // Warm up an on-demand network decoder while the pointer is still moving.
    long RequestAt => decoder == null && source is { Type: not InputType.File, LiveDemuxer: null }
        ? nextRequestAt : Math.Max(nextRequestAt, settleAt);

    bool ShouldDisposeDecoder(DecoderContext context)
    {
        if (unavailable || source is not { } current || decoderSource is not { } previous)
            return true;
        if (ReferenceEquals(previous, current))
            return false;
        if (selectPreviewStream == null || !ReferenceEquals(previous.InputStreams, current.InputStreams) ||
            !ReferenceEquals(previous.LiveDemuxer, current.LiveDemuxer))
            return true;

        // An external low-resolution input might not contain the new playback track.
        return previous.SmallerInput is { } smaller &&
            (context.VideoDemuxer.Url == smaller.Url || context.VideoDemuxer.Url == smaller.UrlFallback);
    }

    void Schedule()
    {
        timer.Stop();
        if (busy)
            return;

        long now = Environment.TickCount64;
        long wakeAt = long.MaxValue;
        if (decoder != null && ShouldDisposeDecoder(decoder))
            wakeAt = now;
        if (HasRequest)
            wakeAt = Math.Min(wakeAt, RequestAt);
        if (wakeAt == long.MaxValue)
            return;

        timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, wakeAt - now));
        timer.Start();
    }

    async void Process(object? sender, EventArgs e)
    {
        timer.Stop();
        busy = true;
        try
        {
            if (decoder is { } old && ShouldDisposeDecoder(old))
                await DisposeDecoder(old);

            if (source is not { } current || latest is not { } request || !HasRequest ||
                Environment.TickCount64 < RequestAt)
                return;

            using var cancellation = new CancellationTokenSource();
            operation = cancellation;
            try
            {
                var context = decoder;
                if (context is { } existing && !ReferenceEquals(decoderSource, current))
                {
                    if (await Task.Run(() => TrySelectTrack(current, existing, cancellation.Token)))
                        decoderSource = current;
                    else if (!cancellation.IsCancellationRequested)
                    {
                        await DisposeDecoder(existing);
                        context = null;
                    }

                    if (!ReferenceEquals(source, current) || cancellation.IsCancellationRequested ||
                        latest is not { } pending || !HasRequest || Environment.TickCount64 < RequestAt)
                        return;
                    request = pending;
                }

                if (context == null || (current.LiveDemuxer != null && !context.VideoDemuxer.ContainsHLSLiveSegment(request.Time)))
                {
                    if (context != null)
                        await DisposeDecoder(context);
                    if (cancellation.IsCancellationRequested || latest == null)
                        return;

                    decoder = context = await Task.Run(() => Open(current, cancellation.Token));
                    decoderSource = current;
                    if (!ReferenceEquals(source, current) || cancellation.IsCancellationRequested)
                        return;
                    if (context == null)
                    {
                        RequestFailed(current, request, opening: true);
                        return;
                    }

                    if (latest is not { } pending || !HasRequest || Environment.TickCount64 < RequestAt)
                        return;
                    request = pending;
                }

                attempted = request.Key;
                nextRequestAt = Environment.TickCount64 + (current.Type == InputType.File ? 125 : 275);
                var image = await Task.Run(() => Decode(current, context, request, cancellation.Token));
                if (!ReferenceEquals(source, current) || cancellation.IsCancellationRequested)
                    return;

                if (image == null)
                {
                    RequestFailed(current, request, opening: false);
                    return;
                }

                failures = 0;
                CacheImage(request.Key, image);
                if (latest is { } target && target.Key.Size == request.Key.Size && (target.Key == request.Key ||
                    (current.LiveDemuxer == null && !target.Key.Accurate && !request.Key.Accurate && IsNearby(current, request.Time, target.Time))))
                    Publish(image, request.Time);
            }
            finally
            {
                operation = null;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Seek preview worker failed ({ex.GetType().Name})");
        }
        finally
        {
            busy = false;
            Schedule();
        }
    }

    Task DisposeDecoder(DecoderContext old)
    {
        decoder = null;
        decoderSource = null;
        return Task.Run(old.Dispose);
    }

    static bool TrySelectTrack(Source source, DecoderContext context, CancellationToken cancellation)
    {
        try
        {
            return selectPreviewStream?.Invoke(context, source.Stream.StreamIndex, source.LiveDemuxer != null, cancellation) == true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Seek preview track switch failed ({ex.GetType().Name})");
            return false;
        }
    }

    void RequestFailed(Source current, FrameRequest request, bool opening)
    {
        if (current.Type == InputType.File)
        {
            if (opening)
            {
                attempted = request.Key;
                nextRequestAt = Environment.TickCount64 + 125;
            }
            if (current.LiveDemuxer == null && (opening || (!request.Key.Accurate && ++failures >= 2)))
                unavailable = true;
        }
        else if (latest != null)
        {
            failures++;
            nextRequestAt = Environment.TickCount64 + 1000 * Math.Min(failures, 2);
            attempted = null;
        }

        if (unavailable || latest?.Key == request.Key)
            Publish(null);
    }

    void CacheImage(FrameKey key, BitmapSource image)
    {
        static int ByteCount(BitmapSource bitmap) => bitmap.PixelWidth * bitmap.PixelHeight * 4;
        int bytes = ByteCount(image);
        while (cache.Count > 0 && (cache.Count >= CacheCapacity || cacheBytes + bytes > CacheByteLimit))
        {
            if (cache.Remove(cacheOrder.Dequeue(), out var old))
                cacheBytes -= ByteCount(old);
        }

        cache.Add(key, image);
        cacheOrder.Enqueue(key);
        cacheBytes += bytes;
    }

    static async Task<DecoderContext?> Open(Source source, CancellationToken cancellation)
    {
        if (source.SmallerInput is { } smaller && OpenInput(smaller, -1, 2500) is { } context)
        {
            if (Math.Abs(context.VideoDemuxer.Duration - source.Duration) <= 2 * TimeSpan.TicksPerSecond)
            {
                discardWarmup?.Invoke(source.Playback, source.Stream);
                return context;
            }

            context.Dispose();
        }
        if (source.Type == InputType.Web && takeWarmup != null)
        {
            try
            {
                var warmed = await takeWarmup(source.Playback, source.Stream, source.LiveDemuxer != null, cancellation)
                    .ConfigureAwait(false);
                if (warmed != null)
                    return warmed;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Warmed seek preview failed ({ex.GetType().Name})");
            }
        }
        return OpenInput(source.Input, source.Stream.StreamIndex, source.Type == InputType.File ? 1500 : NetworkOpenMilliseconds);

        DecoderContext? OpenInput(DemuxerInput input, int streamIndex, int timeoutMilliseconds)
        {
            try
            {
                using var open = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                open.CancelAfter(timeoutMilliseconds);
                return source.LiveDemuxer != null
                    ? DecoderContext.OpenHLSLiveVideoPreview(input, source.Type, streamIndex, source.DemuxerConfig, open.Token)
                    : DecoderContext.OpenVideoPreview(input, source.Type, streamIndex, source.DemuxerConfig, open.Token);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Seek preview open failed ({ex.GetType().Name})");
                return null;
            }
        }
    }

    static BitmapSource? Decode(Source source, DecoderContext context, FrameRequest request, CancellationToken cancellation)
    {
        try
        {
            using var seek = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            seek.CancelAfter(source.Type == InputType.File ? 450 : NetworkFrameMilliseconds);
            var (width, height) = request.Key.Size;
            return source.LiveDemuxer != null
                ? context.GetHLSLiveVideoPreviewFrame(request.Time, width, height, seek.Token)
                : context.GetVideoPreviewFrame(request.Time, request.Key.Accurate, width, height, seek.Token)?.Image;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Seek preview failed ({ex.GetType().Name})");
            return null;
        }
    }

    static Source? CaptureSource(Player player, PlaylistItem item, VideoStream stream, FlyleafSeekPreviewInputTypes types, bool live)
    {
        if ((!live && stream.Demuxer.Duration <= 0) ||
            (stream.TotalFrames <= 1 && FlyleafQueueProgression.IsImageFormat(stream.Demuxer.Name)))
            return null;

        var external = stream.ExternalStream as ExternalVideoStream;
        DemuxerInput input = external ?? (DemuxerInput)item;
        if (input.IOStream != null || input.Url is not { Length: > 0 } url)
            return null;

        InputType type;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile)
                type = uri.IsUnc ? InputType.UNC : InputType.File;
            else if (uri.Scheme is "http" or "https")
                type = InputType.Web;
            else
                return null;
        }
        else if (player.Playlist.InputType is not InputType.Torrent && !url.Contains(':'))
            type = InputType.File;
        else
            return null;

        var category = live ? FlyleafSeekPreviewInputTypes.Live : type switch
        {
            InputType.File => FlyleafSeekPreviewInputTypes.File,
            InputType.UNC => FlyleafSeekPreviewInputTypes.UNC,
            _ => FlyleafSeekPreviewInputTypes.Web
        };
        if (!types.HasFlag(category))
            return null;

        DemuxerInput? smaller = null;
        if (!live && type == InputType.Web && external != null && stream.Height > 360)
        {
            double ratio = (double)stream.Width / stream.Height;
            BindingOperations.AccessCollection(item.ExternalVideoStreams, () =>
            {
                var candidate = item.ExternalVideoStreams
                    .Where(s => s.Height is > 0 and <= 360 && s.IOStream == null &&
                        (s.Width <= 0 || ratio <= 0 || Math.Abs((double)s.Width / s.Height - ratio) < 0.05) &&
                        Uri.TryCreate(s.Url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https")
                    .OrderByDescending(s => s.Height)
                    .ThenBy(s => s.HasAudio)
                    .ThenBy(s => s.BitRate)
                    .FirstOrDefault();
                if (candidate != null)
                    smaller = CopyInput(candidate);
            }, false);
        }

        var demuxerConfig = player.Config.Demuxer.Clone();
        demuxerConfig.ExtraHTTPQueryParamsToUnderlying = CopyOptions(demuxerConfig.ExtraHTTPQueryParamsToUnderlying) ?? [];
        return new(CopyInput(input), smaller, type, player.decoder, stream, demuxerConfig,
            live ? stream.Demuxer : null);
    }

    static DemuxerInput CopyInput(DemuxerInput input) => new()
    {
        Url = input.Url, UrlFallback = input.UrlFallback, Referrer = input.Referrer,
        Cookies = input.Cookies, CookiesFallback = input.CookiesFallback,
        FormatOpt = CopyOptions(input.FormatOpt), HTTPHeaders = CopyOptions(input.HTTPHeaders)
    };

    static Dictionary<string, string>? CopyOptions(Dictionary<string, string>? options) =>
        options == null ? null : new(options, options.Comparer);
}
