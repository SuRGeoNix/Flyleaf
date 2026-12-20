using System.Threading.Channels;

using static FlyleafLib.MediaFramework.MediaSubtitles.TranscriptionResampler;

namespace FlyleafLib.MediaFramework.MediaSubtitles;

internal sealed class LiveTranscriptionAudio(bool buffered) : IDisposable
{
    const int SilenceSamples = SampleRate / 4;

    readonly record struct Frame(nint Pointer, long Timestamp, int Version, bool EndOfStream = false);
    internal readonly record struct Window(ReadOnlyMemory<float> Samples, long Start, long FirstNewSample, int Version, int Continuity)
    {
        internal long End => Start + Samples.Length * TicksPerSample;
    }

    readonly Channel<Frame> frames = Channel.CreateBounded<Frame>(
        new BoundedChannelOptions(buffered ? 512 : 128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true }, Release);
    readonly TranscriptionResampler resampler = new();
    readonly int windowSamples = (buffered ? 5 : 3) * SampleRate;
    readonly int overlapSamples = buffered ? SampleRate / 2 : SampleRate / 3;
    float[] buffer = [];
    int count, overlap, silence, version, windowVersion, continuity;
    bool speech;
    long start, expected = NoTs, capturedThrough = NoTs;

    internal bool Buffered => buffered;
    internal int Version => Volatile.Read(ref version);
    internal int Continuity => Volatile.Read(ref continuity);
    internal long CapturedThrough => Interlocked.Read(ref capturedThrough);

    internal unsafe void Enqueue(AVFrame* frame, long timestamp)
    {
        if (Volatile.Read(ref closed) || frame->sample_rate <= 0 || timestamp == NoTs)
            return;

        int generation = Version;
        var copy = av_frame_clone(frame);
        if (copy == null)
            return;

        if (!frames.Writer.TryWrite(new((nint)copy, timestamp, generation)))
        {
            av_frame_free(ref copy);
            return;
        }

        if (generation == Version)
            Interlocked.Exchange(ref capturedThrough, timestamp + (long)frame->nb_samples * TimeSpan.TicksPerSecond / frame->sample_rate);
    }

    internal void RequestWindow() => frames.Writer.TryWrite(new(0, 0, Version));
    internal void Drain() => frames.Writer.TryWrite(new(0, 0, Version, EndOfStream: true));
    internal void Reset()
    {
        Interlocked.Increment(ref version);
        Interlocked.Exchange(ref capturedThrough, NoTs);
    }

    internal async ValueTask<Window> ReadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var input = await frames.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (input.Version == Version && TryAppend(input, out var window))
                    return window;
            }
            finally { Release(input); }
        }
    }

    unsafe bool TryAppend(Frame input, out Window window)
    {
        window = default;
        if (input.Pointer == 0)
        {
            if (input.Version != windowVersion || count <= overlap)
                return false;
            if (input.EndOfStream)
                Append(resampler.Drain());
            window = Take();
            if (input.EndOfStream)
                ResetWindow(input.Version, discontinuity: false);
            return true;
        }

        var frame = (AVFrame*)input.Pointer;
        if (input.Version != windowVersion || expected == NoTs ||
            Math.Abs(input.Timestamp - expected) > TimeSpan.TicksPerMillisecond * 30)
            ResetWindow(input.Version, discontinuity: true);

        long timestamp = expected == NoTs ? input.Timestamp : expected;
        var samples = resampler.Convert(frame, timestamp, out long firstSample);
        expected = timestamp + (long)frame->nb_samples * TimeSpan.TicksPerSecond / frame->sample_rate;
        if (count == 0)
            start = firstSample;

        Append(samples);

        int minimumSpeech = (buffered ? 2 : 1) * SampleRate;
        if (count < windowSamples && !(speech && count - overlap >= minimumSpeech && silence >= SilenceSamples))
            return false;

        if (!speech && !buffered)
        {
            KeepOverlap();
            return false;
        }

        window = Take();
        return true;
    }

    void Append(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return;

        if (buffer.Length < count + samples.Length)
            Array.Resize(ref buffer, Math.Max(windowSamples, count + samples.Length));
        samples.CopyTo(buffer.AsSpan(count));
        count += samples.Length;

        double energy = 0;
        foreach (float sample in samples)
            energy += sample * sample;
        if (energy / samples.Length < 0.00001)
            silence += samples.Length;
        else
        {
            speech = true;
            silence = 0;
        }
    }

    Window Take()
    {
        var window = new Window(buffer.AsMemory(0, count), start, start + overlap * TicksPerSample, windowVersion, Continuity);
        // The outstanding memory is consumed before the next read.
        var previous = buffer;
        buffer = nextBuffer ?? new float[windowSamples];
        nextBuffer = previous;
        KeepOverlap(previous);
        return window;
    }

    float[] nextBuffer;

    void KeepOverlap(float[] previous = null)
    {
        int first = Math.Max(0, count - overlapSamples);
        overlap = count - first;
        (previous ?? buffer).AsSpan(first, overlap).CopyTo(buffer);
        start += first * TicksPerSample;
        count = overlap;
        silence = 0;
        speech = false;
    }

    void ResetWindow(int generation, bool discontinuity)
    {
        if (discontinuity)
            Interlocked.Increment(ref continuity);
        resampler.Dispose();
        windowVersion = generation;
        expected = NoTs;
        count = overlap = silence = 0;
        speech = false;
    }

    static unsafe void Release(Frame input)
    {
        var pointer = (AVFrame*)input.Pointer;
        av_frame_free(ref pointer);
    }

    bool closed;

    public void Dispose()
    {
        Volatile.Write(ref closed, true);
        frames.Writer.TryComplete();
        while (frames.Reader.TryRead(out var input))
            Release(input);
        resampler.Dispose();
    }
}
