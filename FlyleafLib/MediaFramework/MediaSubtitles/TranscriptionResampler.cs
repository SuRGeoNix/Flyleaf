namespace FlyleafLib.MediaFramework.MediaSubtitles;

internal sealed unsafe class TranscriptionResampler : IDisposable
{
    internal const int SampleRate = 16000;
    internal const long TicksPerSample = TimeSpan.TicksPerSecond / SampleRate;

    SwrContext* context;
    AVChannelLayout layout;
    AVSampleFormat format;
    int inputRate;
    float[] buffer = [];

    internal ReadOnlySpan<float> Convert(AVFrame* frame, long timestamp, out long start)
    {
        var inputLayout = frame->ch_layout;
        if (inputLayout.order == AVChannelOrder.Unspec)
            av_channel_layout_default(&inputLayout, inputLayout.nb_channels);

        var inputFormat = (AVSampleFormat)frame->format;
        fixed (AVChannelLayout* current = &layout)
        {
            if (context == null || inputRate != frame->sample_rate || format != inputFormat ||
                av_channel_layout_compare(current, &inputLayout) != 0)
            {
                Dispose();
                Check(av_channel_layout_copy(current, &inputLayout));
                var mono = AV_CHANNEL_LAYOUT_MONO;
                inputRate = frame->sample_rate;
                format = inputFormat;
                Check(swr_alloc_set_opts2(ref context, &mono, AVSampleFormat.Flt, SampleRate,
                    current, format, inputRate, 0, null));
                Check(swr_init(context));
            }
        }

        start = timestamp - swr_get_delay(context, SampleRate) * TicksPerSample;
        return Convert(frame->extended_data, frame->nb_samples);
    }

    internal ReadOnlySpan<float> Drain()
        => context == null ? [] : Convert(null, 0);

    ReadOnlySpan<float> Convert(byte** input, int samples)
    {
        int capacity = Check(swr_get_out_samples(context, samples));
        if (buffer.Length < capacity)
            buffer = new float[capacity];

        fixed (float* output = buffer)
        {
            byte* data = (byte*)output;
            int written = Check(swr_convert(context, &data, capacity, input, samples));
            return buffer.AsSpan(0, written);
        }
    }

    public void Dispose()
    {
        if (context != null)
            swr_free(ref context);
        fixed (AVChannelLayout* current = &layout)
            av_channel_layout_uninit(current);
    }

    internal static int Check(int result)
        => result >= 0 ? result : throw new IOException(FFmpegEngine.ErrorCodeToMsg(result));
}
