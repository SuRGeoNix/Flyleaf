using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FlyleafLib.MediaPlayer;
using FlyleafLib.Plugins;
using static Flyleaf.Controls.WPF.FlyleafPanelUI;

namespace Flyleaf.Controls.WPF;

internal sealed class FlyleafTranslationModelDownload : StackPanel
{
    readonly TranslatedSubtitles translation;
    readonly ISubtitleTranslator? provider;
    readonly Button button = Button("Download");
    readonly TextBlock status = Text("", secondary: true);
    readonly TextBlock feedback = ValidationMessage();
    readonly string modelName;
    CancellationTokenSource? downloading;
    int progress;

    internal event Action? StatusChanged;

    internal FlyleafTranslationModelDownload(TranslatedSubtitles translation, ISubtitleTranslator? provider = null)
    {
        this.translation = translation;
        this.provider = provider;
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        status.VerticalAlignment = VerticalAlignment.Center;
        status.Margin = new Thickness(0, 0, 8, 0);
        modelName = provider?.ModelName ?? translation.ModelName ?? "Translation model";
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        actions.Children.Add(status);
        actions.Children.Add(button);
        Children.Add(Text(modelName));
        Children.Add(actions);
        Children.Add(feedback);

        button.Click += async (_, _) => await DownloadAsync();
        PropertyChangedEventManager.AddHandler(translation, DownloadStateChanged, nameof(TranslatedSubtitles.IsDownloading));
        PropertyChangedEventManager.AddHandler(translation, DownloadStateChanged, nameof(TranslatedSubtitles.IsModelAvailable));
        Loaded += (_, _) => Refresh();
        Refresh();
    }

    internal void Cancel() => downloading?.Cancel();

    void DownloadStateChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    void Refresh()
    {
        bool installed = provider?.IsModelAvailable ?? translation.IsModelAvailable;
        long bytes = provider?.DownloadBytes ?? translation.DownloadBytes;
        button.Content = downloading == null ? "Download" : "Cancel";
        AutomationProperties.SetName(button, downloading == null ? $"Download {modelName}" : $"Cancel download of {modelName}");
        button.Visibility = installed && downloading == null ? Visibility.Collapsed : Visibility.Visible;
        button.IsEnabled = downloading != null || (!installed && !translation.IsDownloading);
        status.Text = downloading != null ? $"Downloading… {progress}%"
            : installed ? "Installed · Ready offline"
            : translation.IsDownloading ? "Downloading…"
            : $"{bytes / 1_000_000.0:F0} MB download";
        StatusChanged?.Invoke();
    }

    async Task DownloadAsync()
    {
        if (downloading != null)
        {
            downloading.Cancel();
            return;
        }

        using var cancellation = new CancellationTokenSource();
        downloading = cancellation;
        progress = 0;
        feedback.Text = "";
        Refresh();
        var reporter = new Progress<double>(value =>
        {
            int percent = (int)Math.Clamp(value * 100, 0, 100);
            if (!ReferenceEquals(downloading, cancellation) || percent == progress) return;
            progress = percent;
            Refresh();
        });
        try
        {
            if (provider == null)
                await translation.DownloadModelAsync(reporter, cancellation.Token);
            else
                await translation.DownloadPluginModelAsync(provider.Name, reporter, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { feedback.Text = ex.Message; }
        finally
        {
            downloading = null;
            Refresh();
        }
    }
}
