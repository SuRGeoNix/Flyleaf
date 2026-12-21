using System.Linq;

using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaStream;

using static FlyleafLib.MediaFramework.MediaSubtitles.TranscriptionResampler;

namespace FlyleafLib.MediaFramework.MediaSubtitles;

internal sealed unsafe class TranscriptionFileAudio : IDisposable
{
    internal sealed record Source(string Url, Config.DemuxerConfig Config,
        int StreamIndex, long Duration, MediaType DemuxerType, string Decoder, IReadOnlyDictionary<string, string> CodecOptions, int MaxDecodeErrors);

    internal static string GetLocalUrl(Demuxer demuxer, bool allowUnknownDuration = false)
    {
        if (demuxer is not { Disposed: false, Url: { Length: > 0 } url } ||
            (!allowUnknownDuration && (demuxer.IsLive || demuxer.Duration <= 0)) ||
            demuxer.CustomIOContext.stream != null)
            return null;

        int start = 0, end = url.Length;
        // Resolve just the path in a forced-format URL so Demuxer can apply the inline options.
        if (url.StartsWith("fmt://", StringComparison.Ordinal) || url.StartsWith("device://", StringComparison.Ordinal))
        {
            start = url.IndexOf('?') + 1;
            if (start == 0)
                return null;
            int separator = url.IndexOf('&', start);
            if (separator >= 0)
                end = separator;
        }

        string path = FixFileUrl(url[start..end]);
        if (!File.Exists(path))
            return null;

        return url[..start] + Path.GetFullPath(path) + url[end..];
    }

    readonly Demuxer demuxer;
    readonly AudioStream stream;
    readonly int maxDecodeErrors;
    readonly TranscriptionResampler resampler = new();
    AVCodecContext* codec;
    AVPacket* packet;
    AVFrame* frame;

    internal TranscriptionFileAudio(Source source, CancellationToken cancellationToken)
    {
        demuxer = new(source.Config, source.DemuxerType, -1, false, synchronizeCollections: false);
        maxDecodeErrors = Math.Max(1, source.MaxDecodeErrors);
        try
        {
            demuxer.Interrupter.OperationCancellation = cancellationToken;
            var error = demuxer.Open(source.Url);
            cancellationToken.ThrowIfCancellationRequested();
            if (error != null)
                throw new IOException(error);
            if (demuxer.FormatContext->pb == null || demuxer.FormatContext->pb->seekable == 0)
                throw new IOException("The selected audio input is not seekable.");

            stream = demuxer.AudioStreams.FirstOrDefault(s => s.StreamIndex == source.StreamIndex)
                ?? throw new IOException("The selected audio track is unavailable.");
            demuxer.EnableStream(stream);

            var decoder = string.IsNullOrEmpty(source.Decoder)
                ? avcodec_find_decoder(stream.CodecID) : avcodec_find_decoder_by_name(source.Decoder);
            if (decoder == null)
                throw new IOException("The selected audio codec is unavailable.");

            codec = avcodec_alloc_context3(decoder);
            packet = av_packet_alloc();
            frame = av_frame_alloc();
            if (codec == null || packet == null || frame == null)
                throw new OutOfMemoryException();

            Check(avcodec_parameters_to_context(codec, stream.AVStream->codecpar));
            codec->pkt_timebase = stream.AVStream->time_base;
            codec->codec_id = decoder->id; // Keep AudioStream's MP2 override or the explicitly selected decoder.
            AVDictionary* options = null;
            try
            {
                foreach (var (key, value) in source.CodecOptions)
                    _ = av_dict_set(ref options, key, value, 0);
                Check(avcodec_open2(codec, decoder, ref options));
            }
            finally { av_dict_free(ref options); }
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { demuxer.Interrupter.OperationCancellation = default; }
    }

    // Each window includes context on both sides. Sample positions follow the source PTS,
    // including initial offsets, preroll and gaps between packets.
    internal float[] Read(long start, long end, CancellationToken cancellationToken)
    {
        try { return ReadWindow(start, end, cancellationToken); }
        finally
        {
            av_packet_unref(packet);
            av_frame_unref(frame);
        }
    }

    float[] ReadWindow(long start, long end, CancellationToken cancellationToken)
    {
        var samples = new float[(end - start) / TicksPerSample];
        long seek = Math.Max(0, start - TimeSpan.TicksPerSecond);
        // The first window starts at the beginning of a freshly opened demuxer. Subsequent
        // windows, including a return to the beginning, need an explicit seek.
        if (readStarted || seek > 0)
        {
            int result = demuxer.Seek(seek + demuxer.StartTime, false, stream.StreamIndex, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Check(result);
            avcodec_flush_buffers(codec);
        }
        readStarted = true;
        resampler.Dispose();
        long nextInput = NoTs, nextOutput = NoTs;
        bool draining = false;
        int decodeErrors = 0;

        bool SkipDamagedData(int result)
        {
            if (result != AVERROR_INVALIDDATA || ++decodeErrors >= maxDecodeErrors)
                return false;
            if (decodeErrors == 1)
                demuxer.Log.Warn("Skipping damaged data while transcribing audio.");
            return true;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int result = avcodec_receive_frame(codec, frame);
            if (result == AVERROR_EOF)
            {
                if (nextOutput != NoTs)
                    Copy(resampler.Drain(), nextOutput, samples, start);
                return samples;
            }
            if (result != AVERROR(EAGAIN))
            {
                if (SkipDamagedData(result))
                    continue;
                Check(result);
                long pts = frame->best_effort_timestamp != NoTs ? frame->best_effort_timestamp : frame->pts;
                long timestamp = pts == NoTs ? nextInput : (long)(pts * stream.Timebase) - demuxer.StartTime;
                if (timestamp != NoTs && frame->sample_rate > 0)
                {
                    if (nextInput != NoTs)
                    {
                        if (Math.Abs(timestamp - nextInput) <= TimeSpan.TicksPerMillisecond * 10)
                            timestamp = nextInput;
                        else
                        {
                            Copy(resampler.Drain(), nextOutput, samples, start);
                            resampler.Dispose();
                        }
                    }

                    var pcm = resampler.Convert(frame, timestamp, out long firstSample);
                    Copy(pcm, firstSample, samples, start);
                    nextInput = timestamp + (long)frame->nb_samples * TimeSpan.TicksPerSecond / frame->sample_rate;
                    nextOutput = firstSample + pcm.Length * TicksPerSample;
                }
                av_frame_unref(frame);
                if (nextOutput != NoTs && nextOutput >= end)
                    return samples;
                continue;
            }

            if (draining)
                return samples;

            result = demuxer.ReadFrame(packet, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (result == AVERROR(EAGAIN) || SkipDamagedData(result))
                continue;
            if (result == AVERROR_EOF)
            {
                Check(avcodec_send_packet(codec, null));
                draining = true;
                continue;
            }

            Check(result);
            if (packet->stream_index == stream.StreamIndex)
                result = avcodec_send_packet(codec, packet);
            av_packet_unref(packet);
            if (!SkipDamagedData(result))
                Check(result);
        }
    }

    bool readStarted;

    static void Copy(ReadOnlySpan<float> source, long timestamp, Span<float> destination, long start)
    {
        long offset = (long)Math.Round((timestamp - start) / (double)TicksPerSample);
        if (offset >= destination.Length || offset <= -source.Length)
            return;

        if (offset < 0)
        {
            source = source[(int)-offset..];
            offset = 0;
        }

        source[..Math.Min(source.Length, destination.Length - (int)offset)].CopyTo(destination[(int)offset..]);
    }

    public void Dispose()
    {
        resampler.Dispose();
        av_frame_free(ref frame);
        av_packet_free(ref packet);
        avcodec_free_context(ref codec);
        demuxer.Dispose();
    }
}
