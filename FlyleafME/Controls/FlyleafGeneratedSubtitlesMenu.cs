using System.Windows;
using System.Windows.Controls;
using FlyleafLib.MediaPlayer;

namespace Flyleaf.Controls.WPF;

internal static class FlyleafGeneratedSubtitlesMenu
{
    internal static void Add(ItemsControl menu, Player player, Func<bool> isCurrent)
    {
        var subtitles = player.GeneratedSubtitles;
        if (!subtitles.IsAvailable && !subtitles.IsExporting) return;

        var source = player.Playlist.Selected;
        var audio = player.Audio.Stream;
        var group = FlyleafMenuItems.Group(menu, "Generate subtitles");
        bool Current() => !player.IsDisposed && isCurrent() && ReferenceEquals(source, player.Playlist.Selected)
            && ReferenceEquals(audio, player.Audio.Stream);

        if (subtitles.IsDownloadingModel)
            AddItem("Downloading Whisper model…");
        else if (!subtitles.IsModelAvailable && subtitles.IsAvailable)
            AddItem("Download Whisper model", async () => await subtitles.DownloadModelAsync());
        else if (subtitles.IsAvailable)
        {
            AddItem("Generated captions", () =>
            {
                if (subtitles.IsSelected) subtitles.Stop(); else subtitles.Start();
                return Task.CompletedTask;
            }, subtitles.IsSelected);

            if (subtitles.CanExport && !subtitles.IsExporting)
                AddItem("Export SRT…", async () =>
                {
                    var path = FlyleafSubtitleExportDialog.ChoosePath(player, menu, "Export generated subtitles", ".generated");
                    if (path != null && Current())
                        await subtitles.ExportSrtAsync(path);
                });
        }

        if (subtitles.RecognitionLanguages is { Count: > 0 } languages)
        {
            var language = FlyleafMenuItems.Group(group, "Speech language");
            string currentLanguage = subtitles.RecognitionLanguage;
            foreach (var choice in languages)
                AddItem(choice.Label, () =>
                {
                    subtitles.SetRecognitionLanguage(choice.Value);
                    return Task.CompletedTask;
                }, choice.Value == currentLanguage, language);
        }

        if (subtitles.IsExporting)
            FlyleafSubtitleExportDialog.AddCancel(group, "Cancel SRT export", subtitles, () =>
            {
                if (!player.IsDisposed && isCurrent()) subtitles.CancelExport();
            });
        if (subtitles.Error is { Length: > 0 } error)
            AddItem(error);

        void AddItem(string label, Func<Task>? action = null, bool selected = false, ItemsControl? parent = null)
        {
            var item = new MenuItem { Header = label, IsEnabled = action != null, IsChecked = selected };
            item.SetResourceReference(FrameworkElement.StyleProperty, "FlyleafME.ThemeMenuItemStyle");
            item.Click += async (_, _) =>
            {
                if (action == null || !Current()) return;
                try { await action(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Generated subtitles", MessageBoxButton.OK, MessageBoxImage.Error); }
            };
            (parent ?? group).Items.Add(item);
        }
    }
}
