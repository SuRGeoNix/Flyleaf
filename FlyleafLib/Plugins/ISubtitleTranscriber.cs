namespace FlyleafLib.Plugins;

/// <summary>Provides an optional speech recognition backend for generated subtitles.</summary>
public interface ISubtitleTranscriber : IPlugin
{
    bool IsModelAvailable { get; }
    Task DownloadModelAsync(CancellationToken cancellationToken);
    ISubtitleTranscriptionSession Open();

    /// <summary>Captures the settings for one transcript. Equal keys allow reuse of previously generated cues.</summary>
    SubtitleTranscriberProfile CaptureProfile() => new(this, Open);
}

public sealed record SubtitleTranscriberProfile(object Key, Func<ISubtitleTranscriptionSession> Open);

public interface ISubtitleTranscriptionSession : IDisposable
{
    SubtitleTranscriberInfo Info => null;

    /// <summary>Transcribes mono 16 kHz PCM and returns times relative to the first sample, in ticks.</summary>
    IAsyncEnumerable<TranscriptionCue> TranscribeAsync(ReadOnlyMemory<float> samples, CancellationToken cancellationToken);
}

public readonly record struct TranscriptionCue(long Start, long End, string Text);
