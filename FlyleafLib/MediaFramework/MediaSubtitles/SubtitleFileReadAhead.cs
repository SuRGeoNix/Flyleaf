using System.Linq;

using FlyleafLib.MediaFramework.MediaContext;
using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.Plugins;

namespace FlyleafLib.MediaFramework.MediaSubtitles;

/// <summary>Reads text cues from a separate input without queuing video or audio.</summary>
internal sealed unsafe class SubtitleFileReadAhead : IDisposable
{
    internal sealed record Source(string Path, MediaType Type, int Index, AVCodecID Codec, long StartTime,
        SubtitleTranslationInputTypes Kind, IReadOnlyDictionary<string, string> FormatOptions, Config Config, bool SmoothWebVttRollup,
        long Duration, bool RequireSeekable)
    {
        internal bool IsNetwork => Kind != SubtitleTranslationInputTypes.File;
    }

    readonly Demuxer demuxer;
    readonly SubtitlesDecoder decoder;
    readonly int streamIndex;
    readonly long playbackStart;
    long packetBytes;

    internal long BytesRead => Math.Max(packetBytes, demuxer.FormatContext->pb == null ? 0 : demuxer.FormatContext->pb->bytes_read);

    internal static bool CanExport(SubtitlesStream stream) => Resolve(stream, forExport: true) != null;

    static (string Path, SubtitleTranslationInputTypes Kind, bool Standalone)? Resolve(SubtitlesStream stream, bool forExport)
    {
        if (stream is not { IsBitmap: false, Demuxer: { Disposed: false, Url: { Length: > 0 } url } demuxer } ||
            demuxer.CustomIOContext.stream != null || demuxer.IsHLSLive)
            return null;

        // A standalone subtitle format may have no reported duration or support for seeking.
        bool standalone = forExport && demuxer.Type == MediaType.Subs &&
            demuxer.Name is "webvtt" or "srt" or "ass" or "ttml" or "subviewer" or "subviewer1" or "microdvd" or "sami";
        if (demuxer.IsLive && !standalone)
            return null;
        string path = Uri.TryCreate(url, UriKind.Absolute, out var sourceUri) && sourceUri.IsFile
            ? url : TranscriptionFileAudio.GetLocalUrl(demuxer, allowUnknownDuration: standalone);
        if (path != null)
            return (path, Uri.TryCreate(path, UriKind.Absolute, out var file) && file.IsUnc
                ? SubtitleTranslationInputTypes.UNC : SubtitleTranslationInputTypes.File, standalone);
        if ((standalone || demuxer.IsSeekableInput) && Uri.TryCreate(url, UriKind.Absolute, out var address) &&
            address.Scheme is "http" or "https")
            return (url, SubtitleTranslationInputTypes.Web, standalone);
        return null;
    }

    internal static Source Capture(SubtitlesStream stream, DecoderContext context, bool forExport = false)
    {
        if (Resolve(stream, forExport) is not { } inputSource)
            return null;

        var (path, type, standalone) = inputSource;
        if (!forExport && !context.Config.Subtitles.TranslationReadAheadInputTypes.HasFlag(type))
            return null;

        var demuxer = stream.Demuxer;
        var options = demuxer.Config.Clone();
        options.ExtraHTTPQueryParamsToUnderlying = demuxer.Config.ExtraHTTPQueryParamsToUnderlying == null
            ? [] : new(demuxer.Config.ExtraHTTPQueryParamsToUnderlying, demuxer.Config.ExtraHTTPQueryParamsToUnderlying.Comparer);
        if (type != SubtitleTranslationInputTypes.File)
        {
            options.AllowInterrupts = options.AllowReadInterrupts = options.AllowTimeouts = true;
            options.OpenTimeout = options.ReadTimeout = options.SeekTimeout = 4 * TimeSpan.TicksPerSecond;
            options.CloseTimeout = TimeSpan.TicksPerSecond;
            options.ExcludeInterruptFmts = [];
        }
        else if (forExport)
            options.AllowInterrupts = options.AllowReadInterrupts = true;

        Dictionary<string, string> formatOptions = null;
        if (type == SubtitleTranslationInputTypes.Web)
        {
            var input = (DemuxerInput)stream.ExternalStream ?? (demuxer.Type == MediaType.Subs
                ? context.Playlist.Selected?.ExternalSubtitlesStream : context.Playlist.Selected);
            bool useFallback = input?.UrlFallback == path && input.Url != path;
            if (!useFallback && Uri.TryCreate(input?.Url, UriKind.Absolute, out var updated) &&
                updated.Scheme is "http" or "https")
                path = input.Url;
            formatOptions = DecoderContext.WithInputCookies(
                DecoderContext.BuildWebFormatOptions(options, demuxer.Type, input),
                useFallback ? input.CookiesFallback : input?.Cookies);
        }

        return new(path, demuxer.Type, stream.StreamIndex, stream.CodecID, demuxer.StartTime,
            type, formatOptions, new Config(forVideoPreview: true)
        {
            Demuxer = options,
            Subtitles = context.Config.Subtitles.Clone()
        }, context.SubtitlesDecoder.SmoothWebVttRollup, demuxer.Duration, type != SubtitleTranslationInputTypes.File && !standalone);
    }

    internal SubtitleFileReadAhead(Source source, CancellationToken token)
    {
        streamIndex = source.Index;
        playbackStart = source.StartTime;
        demuxer = new(source.Config.Demuxer, source.Type, -1, false, synchronizeCollections: false);
        decoder = new(source.Config) { PlaybackWebVttRollup = source.SmoothWebVttRollup };
        try
        {
            demuxer.Interrupter.OperationCancellation = token;
            string error = demuxer.Open(source.Path, null, source.FormatOptions);
            token.ThrowIfCancellationRequested();
            if (error != null)
            {
                if (demuxer.Interrupter.Timedout)
                    throw new TimeoutException("Opening the subtitle input timed out.");
                throw new IOException(error);
            }

            if (source.RequireSeekable && !demuxer.IsSeekableInput)
                throw new IOException("The reopened subtitle input is not seekable.");

            var stream = demuxer.SubtitlesStreams.FirstOrDefault(candidate => candidate.StreamIndex == streamIndex &&
                candidate.CodecID == source.Codec);
            if (stream == null || stream.IsBitmap || !decoder.Open(stream) || decoder.HasLyrics)
                throw new IOException("The selected text track could not be opened for subtitle read-ahead.");
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { demuxer.Interrupter.OperationCancellation = default; }
    }

    internal void Seek(long position, CancellationToken token)
    {
        // Keep preroll so cues already on screen at the target are still translated.
        long start = Math.Max(0, position - 5 * TimeSpan.TicksPerSecond);
        int result = demuxer.Seek(start + playbackStart, false, -1, token);
        token.ThrowIfCancellationRequested();
        if (demuxer.Interrupter.Timedout)
            throw new TimeoutException("Seeking the subtitle input timed out.");
        if (result < 0)
            throw new IOException(FFmpegEngine.ErrorCodeToMsg(result));
        decoder.Flush();
    }

    internal TranscriptionCue? ReadBounded(CancellationToken token, long byteLimit, out bool atLimit)
    {
        atLimit = false;
        AVPacket* packet = av_packet_alloc();
        if (packet == null)
            throw new OutOfMemoryException();
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (BytesRead >= byteLimit)
                {
                    atLimit = true;
                    return null;
                }
                int result = demuxer.ReadFrame(packet, token);
                token.ThrowIfCancellationRequested();
                if (demuxer.Interrupter.Timedout)
                    throw new TimeoutException("Reading the subtitle input timed out.");
                if (result == AVERROR_EOF)
                    return null;
                if (result < 0)
                    throw new IOException(FFmpegEngine.ErrorCodeToMsg(result));
                packetBytes += Math.Max(0, packet->size);
                if (packet->stream_index != streamIndex)
                {
                    av_packet_unref(packet);
                    continue;
                }

                // The subtitle decoder takes ownership of the packet.
                var subtitlePacket = packet;
                packet = null;
                if (decoder.TryReadTextCue(subtitlePacket, out var frame))
                    return frame.ToTranslationCue(demuxer.StartTime - playbackStart);

                packet = av_packet_alloc();
                if (packet == null)
                    throw new OutOfMemoryException();
            }
        }
        finally { av_packet_free(&packet); }
    }

    public void Dispose()
    {
        decoder.Dispose();
        demuxer.Dispose();
    }
}
