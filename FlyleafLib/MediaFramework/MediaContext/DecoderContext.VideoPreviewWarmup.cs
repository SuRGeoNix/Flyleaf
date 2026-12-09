using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaStream;

namespace FlyleafLib.MediaFramework.MediaContext;

public partial class DecoderContext
{
    const int VideoPreviewWarmupDelayMilliseconds = 750;
    readonly object videoPreviewWarmupLock = new();
    int videoPreviewWarmupUsers, videoPreviewWarmupTimeout;
    VideoPreviewWarmup videoPreviewWarmup;

    /// <summary>
    /// Allows a player-owned context to start a second demuxer during a slow HTTP video open.
    /// Dispose the registration when its consumer no longer needs previews.
    /// </summary>
    public IDisposable EnableVideoPreviewWarmup(int openTimeoutMilliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(openTimeoutMilliseconds);
        lock (videoPreviewWarmupLock)
        {
            if (videoPreviewWarmupUsers++ == 0)
                videoPreviewWarmupTimeout = openTimeoutMilliseconds;
        }
        return new VideoPreviewWarmupRegistration(this);
    }

    sealed class VideoPreviewWarmupRegistration(DecoderContext owner) : IDisposable
    {
        DecoderContext context = owner;

        public void Dispose()
        {
            var old = Interlocked.Exchange(ref context, null);
            if (old == null)
                return;

            lock (old.videoPreviewWarmupLock)
                if (--old.videoPreviewWarmupUsers == 0)
                    old.CancelVideoPreviewWarmup();
        }
    }

    sealed class VideoPreviewWarmup(DemuxerInput input, string url)
    {
        const int Waiting = 0, Preparing = 1, MainCompleted = 2;
        int state;
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly DemuxerInput Input = input;
        internal readonly string Url = url;
        internal Task<DecoderContext> Prepared;

        internal bool TryStart() => Interlocked.CompareExchange(ref state, Preparing, Waiting) == Waiting;
        internal bool CompleteMainOpen() => Interlocked.Exchange(ref state, MainCompleted) == Preparing;

        internal async Task DiscardAsync()
        {
            using (Cancellation)
            {
                Cancellation.Cancel();
                var context = await Prepared.ConfigureAwait(false);
                if (context == null)
                    return;
                await Task.Run(context.Dispose).ConfigureAwait(false);
            }
        }
    }

    VideoPreviewWarmup StartVideoPreviewWarmup(DemuxerInput input, string url, Stream stream,
        IReadOnlyDictionary<string, string> formatOptions)
    {
        lock (videoPreviewWarmupLock)
        {
            CancelVideoPreviewWarmup();
            if (videoPreviewWarmupUsers == 0 || shouldDispose || stream != null ||
                Playlist.InputType != InputType.Web || !Uri.TryCreate(url, UriKind.Absolute, out var address) ||
                address.Scheme is not ("http" or "https"))
                return null;

            var warmup = new VideoPreviewWarmup(input, url);
            int timeout = videoPreviewWarmupTimeout;
            warmup.Prepared = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(VideoPreviewWarmupDelayMilliseconds, warmup.Cancellation.Token).ConfigureAwait(false);
                    if (!warmup.TryStart())
                        return null;
                    using var open = CancellationTokenSource.CreateLinkedTokenSource(warmup.Cancellation.Token);
                    open.CancelAfter(timeout);
                    return PrepareVideoPreview(InputType.Web, Config.Demuxer,
                        preview => preview.VideoDemuxer.Open(url, null, formatOptions), open.Token);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    if (CanDebug) Log.Debug($"Preview warm-up failed: {ex.GetType().Name}");
                    return null;
                }
            });
            return videoPreviewWarmup = warmup;
        }
    }

    void CancelVideoPreviewWarmup(VideoPreviewWarmup expected = null)
    {
        lock (videoPreviewWarmupLock)
        {
            if (videoPreviewWarmup is not { } warmup || (expected != null && !ReferenceEquals(warmup, expected)))
                return;
            videoPreviewWarmup = null;
            _ = warmup.DiscardAsync();
        }
    }

    VideoPreviewWarmup TakeVideoPreviewWarmup(VideoStream stream)
    {
        lock (videoPreviewWarmupLock)
        {
            if (stream == null || !ReferenceEquals(stream, VideoStream) || videoPreviewWarmup is not { } warmup ||
                !ReferenceEquals(warmup.Input, stream.ExternalStream ?? (DemuxerInput)Playlist.Selected) ||
                warmup.Url != stream.Demuxer.Url)
                return null;

            videoPreviewWarmup = null;
            return warmup;
        }
    }

    /// <summary>
    /// Claims a prepared preview for the active video stream. Call off the UI thread.
    /// The caller owns the returned context, or receives null if no prepared preview can be used.
    /// </summary>
    public async Task<DecoderContext> TakeWarmedVideoPreviewAsync(VideoStream stream, bool hlsLive,
        CancellationToken cancellationToken = default)
    {
        var warmup = TakeVideoPreviewWarmup(stream);
        if (warmup == null)
            return null;

        using (warmup.Cancellation)
        using (cancellationToken.Register(warmup.Cancellation.Cancel))
        {
            var preview = await warmup.Prepared.ConfigureAwait(false);
            if (preview == null)
                return null;
            if (ReferenceEquals(stream, VideoStream))
                return FinishVideoPreviewOpen(preview, stream.StreamIndex, hlsLive, cancellationToken);

            preview.Dispose();
            return null;
        }
    }

    /// <summary>Releases a prepared preview if a consumer can use another input for this stream.</summary>
    public void DiscardWarmedVideoPreview(VideoStream stream)
    {
        var warmup = TakeVideoPreviewWarmup(stream);
        if (warmup != null)
            _ = warmup.DiscardAsync();
    }
}
