using System.Windows.Media;

namespace Flyleaf.Controls.WPF;

public enum FlyleafOSDPosition { TopLeft, TopRight, BottomLeft, BottomRight }
/// <summary>Basic text and SubRip subtitle appearance.</summary>
public sealed class FlyleafSubtitleOptions : NotifyPropertyChanged
{
    string family = "Segoe UI", color = "#FFFFFFFF", outlineColor = "#FF000000";
    double size = 48, outline = 1, bottom = 48, maxWidthPercentage = 80;
    bool bold = true, italic, withinVideo = true, formatWebVttCaptions = true;
    public string FontFamily { get => family; set { if (string.IsNullOrWhiteSpace(value) || value.Length > 256) throw new ArgumentException("Choose a font family."); Set(ref family, value.Trim()); } }
    /// <summary>Font size at a 1920-DIP-wide playback area; scales with the view.</summary>
    public double FontSize { get => size; set => Set(ref size, FlyleafTextValues.Number(value, 8, 160)); }
    public bool Bold { get => bold; set => Set(ref bold, value); }
    public bool Italic { get => italic; set => Set(ref italic, value); }
    public string Color { get => color; set => Set(ref color, FlyleafTextValues.Color(value)); }
    public string OutlineColor { get => outlineColor; set => Set(ref outlineColor, FlyleafTextValues.Color(value)); }
    public double OutlineThickness { get => outline; set => Set(ref outline, FlyleafTextValues.Number(value, 0, 12)); }
    public double BottomOffset { get => bottom; set => Set(ref bottom, FlyleafTextValues.Number(value, 0, 500)); }
    /// <summary>Maximum line width as a percentage of the selected subtitle area.</summary>
    public double MaxWidthPercentage { get => maxWidthPercentage; set => Set(ref maxWidthPercentage, FlyleafTextValues.Number(value, 10, 100)); }
    public bool WithinVideo { get => withinVideo; set => Set(ref withinVideo, value); }
    public bool FormatWebVttCaptions { get => formatWebVttCaptions; set => Set(ref formatWebVttCaptions, value); }
    public FlyleafSubtitleOptions Clone() => new()
    {
        FontFamily = FontFamily, FontSize = FontSize, Bold = Bold, Italic = Italic,
        Color = Color, OutlineColor = OutlineColor, OutlineThickness = OutlineThickness,
        BottomOffset = BottomOffset, MaxWidthPercentage = MaxWidthPercentage,
        WithinVideo = WithinVideo, FormatWebVttCaptions = FormatWebVttCaptions
    };
}
public sealed class FlyleafOSDOptions : NotifyPropertyChanged
{
    internal const int ReferenceViewWidth = 960;
    const double MinFontSize = 10, MaxFontSize = 48;
    bool enabled = true;
    bool status = true, errors = true, showMilliseconds = true, scaleTextWithView = true;
    FlyleafVisibilityPolicy timeDisplay = FlyleafVisibilityPolicy.Auto, queueDisplay = FlyleafVisibilityPolicy.Auto;
    double duration = 3.5, size = 12;
    FlyleafOSDPosition position = FlyleafOSDPosition.TopRight, clockPosition = FlyleafOSDPosition.TopLeft;
    public bool Enabled { get => enabled; set => Set(ref enabled, value); }
    public bool ShowStatus { get => status; set => Set(ref status, value); }
    public bool ShowErrors { get => errors; set => Set(ref errors, value); }
    public FlyleafVisibilityPolicy TimeDisplay { get => timeDisplay; set { if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value)); Set(ref timeDisplay, value); } }
    public bool ShowMilliseconds { get => showMilliseconds; set => Set(ref showMilliseconds, value); }
    public FlyleafVisibilityPolicy QueueDisplay { get => queueDisplay; set { if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value)); Set(ref queueDisplay, value); } }
    public double DurationSeconds { get => duration; set => Set(ref duration, FlyleafTextValues.Number(value, 0.5, 15)); }
    /// <summary>Font size in DIPs, at the reference view width when scaling is enabled.</summary>
    public double FontSize { get => size; set => Set(ref size, FlyleafTextValues.Number(value, MinFontSize, MaxFontSize)); }
    /// <summary>Scale OSD text proportionally to the playback view width, using the base size at 960 DIPs.</summary>
    public bool ScaleTextWithView { get => scaleTextWithView; set => Set(ref scaleTextWithView, value); }
    public FlyleafOSDPosition Position { get => position; set { if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value)); Set(ref position, value); } }
    public FlyleafOSDPosition ClockPosition { get => clockPosition; set { if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value)); Set(ref clockPosition, value); } }
    public FlyleafOSDOptions Clone() => new()
    {
        Enabled = Enabled, ShowStatus = ShowStatus, ShowErrors = ShowErrors,
        TimeDisplay = TimeDisplay, ShowMilliseconds = ShowMilliseconds, QueueDisplay = QueueDisplay,
        DurationSeconds = DurationSeconds, FontSize = FontSize, ScaleTextWithView = ScaleTextWithView,
        Position = Position, ClockPosition = ClockPosition
    };

    internal double MinScaledFontSize => Math.Max(MinFontSize, FontSize * 0.75);
    internal double MaxScaledFontSize => Math.Min(MaxFontSize, FontSize * 2);

    internal double GetFontSize(double viewWidth) => ScaleTextWithView && viewWidth > 0
        ? Math.Clamp(FontSize * (viewWidth / ReferenceViewWidth), MinScaledFontSize, MaxScaledFontSize)
        : FontSize;
}
internal static class FlyleafTextValues
{
    internal static double Number(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max ? value : throw new ArgumentOutOfRangeException(nameof(value), $"Enter a value from {min} to {max}.");
    internal static bool IsColor(string? value) => value is { Length: 7 or 9 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);
    internal static string Color(string value)
    {
        if (!IsColor(value)) throw new ArgumentException("Use #RRGGBB or #AARRGGBB.");
        return value.ToUpperInvariant();
    }
    internal static Brush Brush(string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value)); brush.Freeze(); return brush;
    }
}
