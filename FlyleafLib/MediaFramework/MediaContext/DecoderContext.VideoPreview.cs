using System.Linq;
using System.Windows.Media.Imaging;

using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaFrame;

namespace FlyleafLib.MediaFramework.MediaContext;

public unsafe partial class DecoderContext
{
    const int PreviewSourceHeight = 360;

    /// <summary>
    /// Opens an independent, video-only decoder from an already resolved file or media URL.
    /// Returns null if the input cannot provide a seekable video timeline. The caller owns
    /// the context and must serialize frame requests and disposal off the UI thread.
    /// </summary>
    public static DecoderContext OpenVideoPreview(DemuxerInput input, InputType inputType,
        int streamIndex, Config.DemuxerConfig demuxerConfig, CancellationToken cancellationToken = default)
        => OpenPreview(input, inputType, streamIndex, demuxerConfig, false, cancellationToken);

    /// <summary>Opens a preview decoder for the same rendition as the active HLS live video.</summary>
    public static DecoderContext OpenHLSLiveVideoPreview(DemuxerInput input, InputType inputType,
        int streamIndex, Config.DemuxerConfig demuxerConfig, CancellationToken cancellationToken = default)
        => OpenPreview(input, inputType, streamIndex, demuxerConfig, true, cancellationToken);

    static DecoderContext OpenPreview(DemuxerInput input, InputType inputType,
        int streamIndex, Config.DemuxerConfig demuxerConfig, bool hlsLive, CancellationToken cancellationToken)
    {
        if (input?.Url == null || input.IOStream != null || cancellationToken.IsCancellationRequested ||
            inputType is not (InputType.File or InputType.UNC or InputType.Web) ||
            (hlsLive && streamIndex < 0))
            return null;

        var preview = PrepareVideoPreview(inputType, demuxerConfig,
            context => context.OpenDemuxerInput(context.VideoDemuxer, input), cancellationToken);
        return preview == null ? null : FinishVideoPreviewOpen(preview, streamIndex, hlsLive, cancellationToken);
    }

    static DecoderContext PrepareVideoPreview(InputType inputType, Config.DemuxerConfig demuxerConfig,
        Func<DecoderContext, string> openDemuxer, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return null;

        var config = new Config(forVideoPreview: true) { Demuxer = demuxerConfig?.Clone() ?? new() };
        config.Demuxer.config = config;
        config.Demuxer.AllowInterrupts = true;
        config.Demuxer.AllowReadInterrupts = true;
        config.Demuxer.AllowTimeouts = true;
        config.Demuxer.CloseTimeout = TimeSpan.TicksPerSecond;
        config.Video.MaxVerticalResolutionCustom = PreviewSourceHeight;
        config.Video.MaxFrames = 1;
        config.Video.DecoderThreads = Math.Min(2, Environment.ProcessorCount);

        var preview = new DecoderContext(config, -1, true, null, forVideoPreview: true)
        {
            AudioEnabled = false,
            SubtitlesEnabled = false,
            DataEnabled = false
        };
        bool opened = false;

        try
        {
            preview.Playlist.InputType = inputType;
            var demuxer = preview.VideoDemuxer;
            demuxer.Interrupter.OperationCancellation = cancellationToken;
            if (openDemuxer(preview) != null || cancellationToken.IsCancellationRequested || demuxer.VideoStreams.Count == 0)
                return null;

            bool adaptive = demuxer.Name is "hls" or "dash";
            opened = (demuxer.IsLive ? demuxer.Name == "hls" : demuxer.Duration > 0) &&
                (inputType != InputType.Web || adaptive || demuxer.FormatContext->pb == null ||
                    demuxer.FormatContext->pb->seekable != 0);
            return opened ? preview : null;
        }
        finally
        {
            preview.VideoDemuxer.Interrupter.OperationCancellation = default;
            if (!opened)
                preview.Dispose();
        }
    }

    static DecoderContext FinishVideoPreviewOpen(DecoderContext preview, int streamIndex, bool hlsLive,
        CancellationToken cancellationToken)
    {
        bool opened = false;
        try
        {
            opened = preview.TrySelectVideoPreviewStream(streamIndex, hlsLive, cancellationToken);
            return opened ? preview : null;
        }
        finally
        {
            if (!opened)
                preview.Dispose();
        }
    }

    /// <summary>
    /// Selects a video stream on an existing preview demuxer. Serialize this call with frame requests and disposal.
    /// </summary>
    public bool TrySelectVideoPreviewStream(int streamIndex, bool hlsLive, CancellationToken cancellationToken = default)
    {
        var demuxer = VideoDemuxer;
        if (player != null || demuxer.Disposed || demuxer.IsRunning || VideoDecoder.IsRunning ||
            cancellationToken.IsCancellationRequested || demuxer.IsLive != hlsLive)
            return false;

        bool adaptive = demuxer.Name is "hls" or "dash";
        int preferredHeight = Config.Video.MaxVerticalResolution;
        var stream = demuxer.VideoStreams.FirstOrDefault(s => s.StreamIndex == streamIndex);
        if ((hlsLive || !adaptive && streamIndex >= 0) && stream == null)
            return false;

        if (!hlsLive && adaptive && stream != null && stream.Height > preferredHeight && stream.Width > 0)
        {
            double ratio = (double)stream.Width / stream.Height;
            stream = demuxer.VideoStreams
                .Where(s => s.Height > 0 && s.Height <= preferredHeight &&
                    Math.Abs((double)s.Width / s.Height - ratio) < 0.05)
                .MaxBy(s => s.Height) ?? stream;
        }
        stream ??= demuxer.VideoStreams.Where(s => s.Height > 0 && s.Height <= preferredHeight).MaxBy(s => s.Height)
            ?? demuxer.VideoStreams.FirstOrDefault();

        if (stream == null || cancellationToken.IsCancellationRequested)
            return false;
        if (ReferenceEquals(stream, VideoStream))
            return !hlsLive || demuxer.IsHLSLive;

        try
        {
            demuxer.Interrupter.OperationCancellation = cancellationToken;
            if (VideoDecoder.Renderer == null)
                VideoDecoder.InitializeRenderer();
            return Open(stream, defaultAudio: false).Success &&
                (!hlsLive || demuxer.IsHLSLive) && !cancellationToken.IsCancellationRequested;
        }
        finally
        {
            demuxer.Interrupter.OperationCancellation = default;
        }
    }

    /// <summary>
    /// Seeks a context opened by <see cref="OpenVideoPreview"/> and returns one frozen bitmap
    /// and its actual media timestamp in ticks, or null if no frame was decoded.
    /// </summary>
    public (BitmapSource Image, long Timestamp)? GetVideoPreviewFrame(long timestamp, bool accurate,
        uint maxWidth, uint maxHeight, CancellationToken cancellationToken = default)
        => GetVideoPreviewFrame(timestamp, accurate, null, maxWidth, maxHeight, cancellationToken);

    /// <summary>Returns a keyframe thumbnail for a media sequence in the current HLS live video window.</summary>
    public BitmapSource GetHLSLiveVideoPreviewFrame(long segment, uint maxWidth, uint maxHeight,
        CancellationToken cancellationToken = default)
        => GetVideoPreviewFrame(0, false, segment, maxWidth, maxHeight, cancellationToken)?.Image;

    (BitmapSource Image, long Timestamp)? GetVideoPreviewFrame(long timestamp, bool accurate, long? hlsSegment,
        uint maxWidth, uint maxHeight, CancellationToken cancellationToken)
    {
        if (player != null || VideoStream == null || VideoDecoder.IsRunning || VideoDemuxer.IsRunning ||
            VideoDemuxer.IsHLSLive != hlsSegment.HasValue || maxWidth == 0 || maxHeight == 0 || cancellationToken.IsCancellationRequested)
            return null;

        long frameDuration = Math.Max(VideoStream.FrameDuration, TimeSpan.TicksPerMillisecond);
        long duration = VideoStream.Duration > 0 ? Math.Min(VideoStream.Duration, VideoDemuxer.Duration) : VideoDemuxer.Duration;
        long lastTimestamp = Math.Max(0, duration - frameDuration);
        timestamp = Math.Clamp(timestamp, 0, lastTimestamp);
        long ms = timestamp / TimeSpan.TicksPerMillisecond;
        var interrupter = VideoDemuxer.Interrupter;
        interrupter.OperationCancellation = cancellationToken;

        try
        {
            long target = accurate ? timestamp : -1;
            var frame = hlsSegment is long segment
                ? DecodeHLSLivePreviewFrame(segment, cancellationToken)
                : DecodePreviewFrame(ms, target, cancellationToken);
            // Some demuxers can land after the target even on a backward seek.
            if (accurate && ms > 0 && !cancellationToken.IsCancellationRequested &&
                (frame == null || frame.Timestamp - timestamp > frameDuration))
                frame = DecodePreviewFrame(Math.Max(0, ms - 3000), target, cancellationToken);

            var renderer = VideoDecoder.Renderer;
            if (frame == null || cancellationToken.IsCancellationRequested)
                return null;

            var ratio = renderer.curRatio;
            if (!double.IsFinite(ratio) || ratio <= 0)
                ratio = (double)maxWidth / maxHeight;

            uint width = (uint)Math.Clamp(Math.Round(maxHeight * ratio), 1, maxWidth);
            uint height = (uint)Math.Clamp(Math.Round(width / ratio), 1, maxHeight);
            renderer.RenderRequest(frame);
            var image = renderer.TakeSnapshotBitmapSource(width, height);
            return image != null && !cancellationToken.IsCancellationRequested ? (image, frame.Timestamp) : null;
        }
        finally
        {
            interrupter.OperationCancellation = default;
        }
    }

    VideoFrame DecodePreviewFrame(long ms, long target, CancellationToken cancellationToken)
    {
        if (Seek(ms, seekInQueue: false) < 0 || cancellationToken.IsCancellationRequested)
            return null;

        GetVideoFrame(target, cancellationToken, out _);
        return VideoDecoder.Renderer.Frames.TryDequeue(out var frame) ? frame : null;
    }

    VideoFrame DecodeHLSLivePreviewFrame(long segment, CancellationToken cancellationToken)
    {
        var demuxer = VideoDemuxer;
        if (demuxer.HLSFirstTimestamp == NoTs)
        {
            GetVideoFrame(-1, cancellationToken, out _);
            VideoDecoder.Flush();
        }

        long firstTimestamp = demuxer.HLSFirstTimestamp;
        if (firstTimestamp == NoTs || cancellationToken.IsCancellationRequested ||
            !demuxer.TryGetHLSLiveSegmentOffset(segment, out long offset) ||
            demuxer.Seek(firstTimestamp + offset, false, VideoStream.StreamIndex) < 0 ||
            !demuxer.IsCurrentHLSLiveSegment(segment))
            return null;

        VideoDecoder.Flush();
        GetVideoFrame(-1, cancellationToken, out _);
        if (cancellationToken.IsCancellationRequested || !demuxer.IsCurrentHLSLiveSegment(segment))
        {
            VideoDecoder.Flush();
            return null;
        }
        return VideoDecoder.Renderer.Frames.TryDequeue(out var frame) ? frame : null;
    }
}
