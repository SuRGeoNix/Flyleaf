using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using global::Whisper.net.LibraryLoader;

namespace FlyleafLib.Plugins.Whisper;

public sealed class Whisper : PluginBase, ISubtitleTranscriberSettings
{
    static readonly WhisperAssets Assets = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flyleaf", "Whisper"));
    static readonly SubtitleTranscriberChoice[] ModelChoices =
    [
        new("base", "Base · 148 MB"),
        new("small-q5_1", "Small Q5 · 190 MB"),
        new("custom", "Custom file")
    ];

    string CustomModelPath => GetOption("ModelPath")?.Trim();
    string ModelPath(string selection) => selection == "custom"
        ? Environment.ExpandEnvironmentVariables(CustomModelPath ?? "") : Assets.ModelPath(selection);

    public IReadOnlyList<SubtitleTranscriberChoice> Models => ModelChoices;
    public IReadOnlyList<SubtitleTranscriberChoice> Languages => WhisperLanguages.GetChoices(SelectedModel == "custom");
    public string SelectedModel
    {
        get
        {
            string model = GetOption("Model");
            return model is "base" or "small-q5_1" or "custom"
                ? model : string.IsNullOrWhiteSpace(CustomModelPath) ? "base" : "custom";
        }
    }
    public bool IsModelAvailable => File.Exists(ModelPath(SelectedModel));
    public string GetLanguageCode(string language) => WhisperLanguages.GetCode(language, SelectedModel == "custom");

    public override void OnLoaded()
        => IsEnabled = RuntimeInformation.ProcessArchitecture == Architecture.X64;

    public override Dictionary<string, string> GetDefaultOptions() => new()
    {
        ["Model"] = "",
        ["ModelPath"] = "",
        ["Language"] = "auto",
        ["VocabularyHint"] = "",
        ["UseGPU"] = bool.TrueString,
        ["UseSpeechDetection"] = bool.TrueString,
        ["SpeechThreshold"] = "50"
    };

    public ISubtitleTranscriptionSession Open() => CaptureProfile().Open();

    public SubtitleTranscriberProfile CaptureProfile()
    {
        string model = SelectedModel;
        string language = WhisperLanguages.GetCode(GetOption("Language"), model == "custom")
            ?? throw new InvalidOperationException("Choose a supported language in the Whisper plugin settings.");
        string vadModel = OptionEnabled("UseSpeechDetection") && File.Exists(Assets.VadPath) ? Assets.VadPath : null;
        int threshold = int.TryParse(GetOption("SpeechThreshold"), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            && value is >= 1 and <= 99 ? value : 50;
        var settings = new RecognitionSettings(ModelPath(model), vadModel, language, OptionEnabled("UseGPU"),
            GetOption("VocabularyHint")?.Trim() ?? "", threshold);
        return new(settings, settings.Open);
    }

    sealed record RecognitionSettings(string Model, string VadModel, string Language, bool UseGpu, string Prompt, int SpeechThreshold)
    {
        static readonly object RuntimeGate = new();

        internal WhisperSession Open()
        {
            if (RuntimeOptions.LoadedLibrary != null)
                return CreateSession();

            lock (RuntimeGate)
            {
                if (RuntimeOptions.LoadedLibrary == null)
                    Assets.ConfigureRuntime();
                return CreateSession();
            }
        }

        WhisperSession CreateSession() => new(Model, VadModel, Language, UseGpu, Prompt, SpeechThreshold / 100f);
    }

    string GetOption(string key) => Options is { } options && options.TryGetValue(key, out var value) ? value : null;

    bool OptionEnabled(string key) => !bool.TryParse(GetOption(key), out bool enabled) || enabled;

    public IReadOnlyList<SubtitleTranscriberDownload> GetDownloads()
    {
        string model = SelectedModel;
        bool installed = File.Exists(ModelPath(model));
        bool hasVad = File.Exists(Assets.VadPath);
        bool hasVulkan = Assets.IsDownloadedVulkanAvailable;
        return
        [
            new("Selected model", installed ? "Available" : model == "custom" ? "Choose an existing GGML file" : "Download required",
                !installed && model != "custom" ? token => Assets.DownloadModelAsync(model, token) : null),
            new("Speech detector", hasVad ? "Available" : "Optional · about 1 MB", hasVad ? null : Assets.DownloadVadAsync),
            new("Vulkan runtime", hasVulkan
                ? RuntimeOptions.LoadedLibrary is RuntimeLibrary.Cpu or RuntimeLibrary.CpuNoAvx ? "Available · restart Flyleaf to use it" : "Available"
                : "Optional · 37 MB", hasVulkan ? null : Assets.DownloadVulkanAsync)
        ];
    }

    public async Task DownloadModelAsync(CancellationToken cancellationToken)
    {
        string model = SelectedModel;
        if (!File.Exists(ModelPath(model)))
        {
            if (model == "custom")
                throw new FileNotFoundException("The custom Whisper model was not found. Choose an existing file in plugin settings.", CustomModelPath);
            await Assets.DownloadModelAsync(model, cancellationToken).ConfigureAwait(false);
        }
        if (OptionEnabled("UseSpeechDetection"))
            await Assets.DownloadVadAsync(cancellationToken).ConfigureAwait(false);
    }
}
