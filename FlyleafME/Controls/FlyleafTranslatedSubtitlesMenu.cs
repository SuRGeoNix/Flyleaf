using System.Windows;
using System.Windows.Controls;
using FlyleafLib.MediaPlayer;

namespace Flyleaf.Controls.WPF;

internal static class FlyleafTranslatedSubtitlesMenu
{
    internal static void Add(ItemsControl menu, Player player, Func<bool> isCurrent, FlyleafAppearanceOptions? appearance)
    {
        var translation = player.Subtitles.Translation;
        if (!translation.IsExporting && !translation.CanTranslate)
            return;

        var group = FlyleafMenuItems.Group(menu, "Translate subtitles");
        bool PlayerCurrent() => !player.IsDisposed && isCurrent();
        if (translation.IsExporting)
        {
            FlyleafSubtitleExportDialog.AddCancel(group, "Cancel translated SRT export", translation, () =>
            {
                if (PlayerCurrent()) translation.CancelExport();
            });
            return;
        }

        if (translation.IsDownloading)
        {
            FlyleafMenuItems.Add(group, "Downloading translation model…", null);
            return;
        }

        if (!translation.IsModelAvailable)
        {
            FlyleafMenuItems.Add(group, $"Download {translation.ModelName ?? "translation"} model", async () =>
            {
                if (!PlayerCurrent() || !translation.CanTranslate || translation.IsModelAvailable) return;
                try { await translation.DownloadModelAsync(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Translate subtitles", MessageBoxButton.OK, MessageBoxImage.Error); }
            });
            return;
        }

        var item = player.Playlist.Selected;
        var track = player.SubtitlesDecoder.SubtitlesStream;
        var audio = player.Audio.Stream;
        bool generated = player.GeneratedSubtitles.IsSelected;
        bool Current() => PlayerCurrent() && ReferenceEquals(item, player.Playlist.Selected)
            && generated == player.GeneratedSubtitles.IsSelected
            && (generated ? ReferenceEquals(audio, player.Audio.Stream) : ReferenceEquals(track, player.SubtitlesDecoder.SubtitlesStream));

        void Add(string label, bool forExport)
        {
            var action = FlyleafMenuItems.Add(group, label, null);
            action.IsEnabled = true;
            action.Click += async (_, _) =>
            {
                if (!Current() || translation.IsExporting) return;
                try
                {
                    var dialog = new FlyleafSubtitleTranslationDialog(player, appearance, forExport);
                    if (FlyleafSubtitleExportDialog.Owner(menu) is { IsVisible: true } owner)
                        dialog.Owner = owner;
                    using (FlyleafPopupActivity.Hold(player))
                        if (dialog.ShowDialog() != true || !Current()) return;

                    if (!forExport)
                    {
                        translation.Start(dialog.SourceLanguage!, dialog.TargetLanguage!);
                        return;
                    }

                    var path = FlyleafSubtitleExportDialog.ChoosePath(player, menu, "Export translated subtitles", $".{dialog.TargetLanguage}");
                    if (path != null && Current())
                        await translation.ExportSrtAsync(path, dialog.SourceLanguage!, dialog.TargetLanguage!);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Translate subtitles", MessageBoxButton.OK, MessageBoxImage.Error); }
            };
        }

        Add(translation.IsSelected ? "Change playback languages…" : "Translate during playback…", forExport: false);
        if (translation.IsSelected)
            FlyleafMenuItems.Add(group, "Stop playback translation", () => { if (Current()) translation.Stop(); });
        if (translation.CanExport)
            Add("Export translated SRT…", forExport: true);
    }
}
