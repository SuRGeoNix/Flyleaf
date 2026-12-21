using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace FlyleafLib.Plugins.M2M100;

public sealed class M2M100 : PluginBase, ISubtitleTranslator
{
    const string ExportBeamWidthOption = "ExportBeamWidth";
    const int DefaultExportBeamWidth = 3;
    const int MaxExportBeamWidth = 6;
    static readonly Lazy<nint> NativeRuntime = new(() =>
    {
        string path = Path.Combine(Path.GetDirectoryName(typeof(M2M100).Assembly.Location)!, "native", "win-x64", "onnxruntime.dll");
        return File.Exists(path) ? NativeLibrary.Load(path) : 0;
    });

    static readonly string[] Codes = M2M100Session.LanguageCodes.Split(' ');
    static readonly IReadOnlyList<SubtitleTranslationLanguage> Choices = Array.AsReadOnly(
        Codes.Select(code => new SubtitleTranslationLanguage(code, Language.Get(code).TopCulture?.EnglishName ?? code))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());

    public IReadOnlyList<SubtitleTranslationLanguage> Languages => Choices;
    public string ModelName => "M2M100 418M";
    public long DownloadBytes => M2M100Assets.TotalBytes;
    public bool IsModelAvailable => M2M100Assets.Available;

    public Task DownloadModelAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => M2M100Assets.DownloadAsync(progress, cancellationToken);

    public override Dictionary<string, string> GetDefaultOptions() => new()
    {
        [ExportBeamWidthOption] = DefaultExportBeamWidth.ToString(CultureInfo.InvariantCulture)
    };

    public ISubtitleTranslationSession Open(string sourceLanguage, string targetLanguage)
        => Open(sourceLanguage, targetLanguage, beamWidth: 1);

    public ISubtitleTranslationSession OpenForExport(string sourceLanguage, string targetLanguage)
    {
        int beamWidth = int.TryParse(Options?.GetValueOrDefault(ExportBeamWidthOption), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out int configured)
            ? Math.Clamp(configured, 1, MaxExportBeamWidth) : DefaultExportBeamWidth;
        return Open(sourceLanguage, targetLanguage, beamWidth);
    }

    ISubtitleTranslationSession Open(string sourceLanguage, string targetLanguage, int beamWidth)
    {
        int source = Array.IndexOf(Codes, sourceLanguage);
        int target = Array.IndexOf(Codes, targetLanguage);
        if (source < 0 || target < 0)
            throw new ArgumentException("Choose a supported source and target language.");
        if (!IsModelAvailable)
            throw new InvalidOperationException("Download the M2M100 model before starting translation.");

        _ = NativeRuntime.Value;
        using var options = new SessionOptions { IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };
        return new TranslationSession(new M2M100Session(M2M100Assets.DirectoryPath, options), source, target, beamWidth);
    }

    sealed class TranslationSession(M2M100Session model, int source, int target, int beamWidth) : ISubtitleTranslationSession
    {
        public string Translate(string text, CancellationToken cancellationToken)
            => model.Translate(text, source, target, beamWidth, cancellationToken);

        public void Dispose() => model.Dispose();
    }
}
