using System.IO;
using System.Windows;
using System.Windows.Controls;
using FlyleafLib.MediaPlayer;
using Microsoft.Win32;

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
                    var dialog = new SaveFileDialog
                    {
                        Title = "Export generated subtitles",
                        Filter = "SubRip subtitles|*.srt",
                        DefaultExt = ".srt",
                        FileName = Path.GetFileNameWithoutExtension(audio?.Demuxer.Url) + ".generated.srt"
                    };
                    using (FlyleafPopupActivity.Hold(player))
                        if (dialog.ShowDialog() != true || !Current()) return;
                    await subtitles.ExportSrtAsync(dialog.FileName);
                });
        }

        if (subtitles.IsExporting)
            AddItem($"Cancel SRT export ({subtitles.ExportProgress}%)", () =>
            {
                subtitles.CancelExport();
                return Task.CompletedTask;
            });
        if (subtitles.Error is { Length: > 0 } error)
            AddItem(error);

        void AddItem(string label, Func<Task>? action = null, bool selected = false)
        {
            var item = new MenuItem { Header = label, IsEnabled = action != null, IsChecked = selected };
            item.SetResourceReference(FrameworkElement.StyleProperty, "FlyleafME.ThemeMenuItemStyle");
            item.Click += async (_, _) =>
            {
                if (!Current() || action == null) return;
                try { await action(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Generated subtitles", MessageBoxButton.OK, MessageBoxImage.Error); }
            };
            group.Items.Add(item);
        }
    }
}
