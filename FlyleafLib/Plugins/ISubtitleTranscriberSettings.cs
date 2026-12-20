namespace FlyleafLib.Plugins;

/// <summary>Optional choices and downloads exposed by a subtitle transcription plugin.</summary>
public interface ISubtitleTranscriberSettings : ISubtitleTranscriber
{
    IReadOnlyList<SubtitleTranscriberChoice> Models { get; }
    IReadOnlyList<SubtitleTranscriberChoice> Languages { get; }
    string SelectedModel { get; }
    string GetLanguageCode(string language);
    IReadOnlyList<SubtitleTranscriberDownload> GetDownloads();
}

public sealed record SubtitleTranscriberChoice(string Value, string Label);
public sealed record SubtitleTranscriberDownload(string Name, string Status, Func<CancellationToken, Task> Download = null);
public sealed record SubtitleTranscriberInfo(string Model, string Runtime);
