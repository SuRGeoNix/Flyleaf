namespace FlyleafLib.Plugins;

/// <summary>Provides translation of plain subtitle text between its supported languages.</summary>
public interface ISubtitleTranslator : IPlugin
{
    IReadOnlyList<SubtitleTranslationLanguage> Languages { get; }
    string ModelName { get; }
    long DownloadBytes { get; }
    bool IsModelAvailable { get; }
    Task DownloadModelAsync(IProgress<double> progress, CancellationToken cancellationToken);
    ISubtitleTranslationSession Open(string sourceLanguage, string targetLanguage);

    /// <summary>Opens a session for full-track export, which may use slower decoding.</summary>
    ISubtitleTranslationSession OpenForExport(string sourceLanguage, string targetLanguage) => Open(sourceLanguage, targetLanguage);
}

public sealed record SubtitleTranslationLanguage(string Code, string Name);

public interface ISubtitleTranslationSession : IDisposable
{
    string Translate(string text, CancellationToken cancellationToken);
}
