using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using global::Whisper.net;
using global::Whisper.net.LibraryLoader;

namespace FlyleafLib.Plugins.Whisper;

internal sealed class WhisperSession : ISubtitleTranscriptionSession
{
    const int SampleRate = 16000;
    const long TicksPerSample = TimeSpan.TicksPerSecond / SampleRate;
    const int SpeechPadding = SampleRate * 2 / 5;

    readonly WhisperFactory factory;
    readonly WhisperVadFactory vadFactory;
    readonly WhisperVadProcessor vad;
    readonly string language;
    readonly string prompt;
    WhisperProcessor processor;

    public SubtitleTranscriberInfo Info { get; }

    internal WhisperSession(string model, string vadModel, string language, bool useGpu, string prompt, float speechThreshold)
    {
        this.language = language;
        this.prompt = prompt?.Trim();
        try
        {
            factory = WhisperFactory.FromPath(model, new() { UseGpu = useGpu });
            if (vadModel != null)
            {
                vadFactory = WhisperVadFactory.FromPath(vadModel);
                vad = vadFactory.CreateBuilder().WithUseGpu(false).WithThreads(1).WithThreshold(speechThreshold).Build();
            }
            var runtime = RuntimeOptions.LoadedLibrary;
            string backend = !useGpu || runtime is null or RuntimeLibrary.Cpu or RuntimeLibrary.CpuNoAvx ? "CPU" : runtime.ToString();
            Info = new(Path.GetFileNameWithoutExtension(model), backend);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    WhisperProcessor CreateProcessor()
    {
        var builder = factory.CreateBuilder()
            .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 4))
            .WithNoContext();
        if (string.IsNullOrWhiteSpace(language) || string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase))
            builder.WithLanguageDetection();
        else
            builder.WithLanguage(language);
        if (!string.IsNullOrEmpty(prompt))
            builder.WithPrompt(prompt);
        return builder.Build();
    }

    public async IAsyncEnumerable<TranscriptionCue> TranscribeAsync(ReadOnlyMemory<float> samples,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (samples.IsEmpty || IsSilent(samples.Span))
            yield break;

        // Keep context around speech, while excluding long stretches of music or silence
        // before and after it. Segment times still refer to the caller's original window.
        long offset = 0;
        if (vad != null)
        {
            var speech = vad.DetectSpeech(samples.Span);
            if (speech.Count == 0)
                yield break;

            int start = (int)Math.Clamp(speech[0].Start.Ticks / TicksPerSample - SpeechPadding, 0, samples.Length);
            int end = (int)Math.Clamp(speech[^1].End.Ticks / TicksPerSample + SpeechPadding, start, samples.Length);
            if (start == end)
                yield break;

            samples = samples[start..end];
            offset = start * TicksPerSample;
        }

        processor ??= CreateProcessor();
        bool completed = false;
        try
        {
            await foreach (var segment in processor.ProcessAsync(samples, cancellationToken).ConfigureAwait(false))
                yield return new(segment.Start.Ticks + offset, Math.Min(segment.End.Ticks, samples.Length * TicksPerSample) + offset, segment.Text);
            completed = true;
        }
        finally
        {
            // The async enumerator can return on cancellation before native inference stops.
            if (!completed)
            {
                await processor.DisposeAsync().ConfigureAwait(false);
                processor = null;
            }
        }
    }

    static bool IsSilent(ReadOnlySpan<float> samples)
    {
        double energy = 0;
        foreach (float sample in samples)
            energy += sample * sample;
        return energy / samples.Length < 0.000001;
    }

    public void Dispose()
    {
        vad?.Dispose();
        vadFactory?.Dispose();
        processor?.Dispose();
        factory?.Dispose();
    }
}
