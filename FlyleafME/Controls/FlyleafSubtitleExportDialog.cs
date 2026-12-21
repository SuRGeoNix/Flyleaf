using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using FlyleafLib.MediaPlayer;
using Microsoft.Win32;

namespace Flyleaf.Controls.WPF;

internal static class FlyleafSubtitleExportDialog
{
    internal static void AddCancel(ItemsControl menu, string label, object source, Action cancel)
    {
        var item = FlyleafMenuItems.Add(menu, label, cancel);
        item.SetBinding(HeaderedItemsControl.HeaderProperty, new Binding("ExportProgress")
        {
            Source = source,
            Converter = ExportProgressLabel.Instance,
            ConverterParameter = label
        });
        item.SetBinding(UIElement.IsEnabledProperty, new Binding("IsExporting") { Source = source });
    }

    sealed class ExportProgressLabel : IValueConverter
    {
        internal static readonly ExportProgressLabel Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is int percent && percent >= 0 ? $"{parameter} ({percent}%)" : parameter;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    internal static Window? Owner(ItemsControl menu)
    {
        while (menu is MenuItem && ItemsControl.ItemsControlFromItemContainer(menu) is { } parent)
            menu = parent;
        return Window.GetWindow((menu as ContextMenu)?.PlacementTarget ?? menu);
    }

    internal static string? ChoosePath(Player player, ItemsControl menu, string title, string suffix)
    {
        string name = player.Playlist.Selected?.Title ?? "";
        var invalid = Path.GetInvalidFileNameChars();
        string filename = string.Concat(name.Select(character => invalid.Contains(character) ? '_' : character)).Trim(' ', '.');
        var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = "SubRip subtitles|*.srt",
            DefaultExt = ".srt",
            FileName = (filename.Length == 0 ? "subtitles" : filename) + suffix + ".srt"
        };
        using var hold = FlyleafPopupActivity.Hold(player);
        bool? result = Owner(menu) is { IsVisible: true } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return result == true ? dialog.FileName : null;
    }
}
