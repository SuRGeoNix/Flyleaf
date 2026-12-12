using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using FlyleafLib.Plugins;

namespace Flyleaf.Controls.WPF;

/// <summary>Passive, wrapped, outlined text. Uses geometry only when text, style or layout changes.</summary>
public sealed class FlyleafSubtitleText : FrameworkElement
{
    internal const double PlaybackBarGap = 4;

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(FlyleafSubtitleText), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender, Invalidate));
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public static readonly DependencyProperty OptionsProperty = DependencyProperty.Register(nameof(Options), typeof(FlyleafSubtitleOptions), typeof(FlyleafSubtitleText), new PropertyMetadata(null, OptionsChanged));
    public FlyleafSubtitleOptions? Options { get => (FlyleafSubtitleOptions?)GetValue(OptionsProperty); set => SetValue(OptionsProperty, value); }
    /// <summary>Video rectangle normalized to the playback surface. Empty indicates that the video viewport is unavailable.</summary>
    public static readonly DependencyProperty VideoViewportProperty = DependencyProperty.Register(nameof(VideoViewport), typeof(Rect), typeof(FlyleafSubtitleText), new FrameworkPropertyMetadata(new Rect(0, 0, 1, 1), FrameworkPropertyMetadataOptions.AffectsRender, Invalidate));
    public Rect VideoViewport { get => (Rect)GetValue(VideoViewportProperty); set => SetValue(VideoViewportProperty, value); }
    static readonly FlyleafSubtitleOptions defaults = new();
    static readonly Regex speakerPrefix = new(@"^([ \t]*)>>(?=[ \t]+\S)", RegexOptions.Multiline);
    static readonly Regex captionAnnotation = new(@"(?<![\[［])(?:\[[^\[\]［］\r\n]+\]|［[^\[\]［］\r\n]+］)(?![\]］])");
    Geometry? geometry;
    FormattedText? layout;
    Geometry? lyricHighlight;
    (int Start, int Length)? activeLyricSpan;
    Brush fill = Brushes.White;
    Pen? pen;
    Point origin;
    Rect clip, inkBounds;
    Rect playbackBarBounds = Rect.Empty;
    bool isWebVtt;

    internal event Action? DisplayScaleChanged;

    internal (int Start, int Length)? ActiveLyricSpan
    {
        get => activeLyricSpan;
        set
        {
            if (activeLyricSpan == value) return;
            activeLyricSpan = value;
            lyricHighlight = null;
            InvalidateVisual();
        }
    }

    internal bool IsWebVtt
    {
        get => isWebVtt;
        set
        {
            if (isWebVtt == value) return;
            isWebVtt = value;
            Reset();
        }
    }

    internal Rect PlaybackBarBounds
    {
        get => playbackBarBounds;
        set
        {
            if (playbackBarBounds == value) return;
            playbackBarBounds = value;
            InvalidateVisual();
        }
    }

    public FlyleafSubtitleText() { IsHitTestVisible = false; Focusable = false; }
    static void Invalidate(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((FlyleafSubtitleText)d).Reset();
    static void OptionsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var text = (FlyleafSubtitleText)d;
        if (e.OldValue is FlyleafSubtitleOptions old) PropertyChangedEventManager.RemoveHandler(old, text.StyleChanged, "");
        if (e.NewValue is FlyleafSubtitleOptions current) PropertyChangedEventManager.AddHandler(current, text.StyleChanged, "");
        text.Reset();
    }
    void StyleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Dispatcher.CheckAccess()) Reset(); else Dispatcher.BeginInvoke(new Action(Reset));
    }
    void Reset()
    {
        geometry = null;
        layout = null;
        lyricHighlight = null;
        InvalidateVisual();
    }
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo) { base.OnRenderSizeChanged(sizeInfo); Reset(); }
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Reset();
        DisplayScaleChanged?.Invoke();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (string.IsNullOrWhiteSpace(Text) || ActualWidth < 2 || ActualHeight < 2) return;
        if (geometry == null) Build();
        if (geometry == null) return;
        dc.PushClip(new RectangleGeometry(clip));
        dc.PushTransform(new TranslateTransform(origin.X, origin.Y - PlaybackBarLift()));
        // Draw outline behind fill; the fill covers the inward half of the stroke.
        dc.DrawGeometry(fill, pen, geometry); dc.DrawGeometry(fill, null, geometry);
        if (activeLyricSpan is { } span && span.Start >= 0 && span.Length > 0 && span.Start <= Text.Length - span.Length)
        {
            // Use the existing layout so wrapping, shaping and positioning stay stable as the active word changes.
            lyricHighlight ??= layout?.BuildHighlightGeometry(new Point(), span.Start, span.Length);
            if (lyricHighlight != null)
            {
                dc.PushClip(lyricHighlight);
                dc.DrawGeometry(Brushes.Gold, null, geometry);
                dc.Pop();
            }
        }
        dc.Pop(); dc.Pop();
    }

    double PlaybackBarLift()
    {
        if (playbackBarBounds.IsEmpty || inkBounds.IsEmpty) return 0;
        var positioned = inkBounds;
        positioned.Offset(origin.X, origin.Y);
        var visible = Rect.Intersect(positioned, clip);
        var overlap = Rect.Intersect(visible, playbackBarBounds);
        if (overlap.IsEmpty || overlap.Width <= 0 || overlap.Height <= 0) return 0;

        // Preserve the chosen viewport even when the space above the bar is too small.
        return Math.Min(visible.Top - clip.Top, positioned.Bottom - playbackBarBounds.Top + PlaybackBarGap);
    }

    void Build()
    {
        var o = Options ?? defaults;
        var area = new Rect(0, 0, ActualWidth, ActualHeight);
        if (o.WithinVideo)
        {
            var viewport = VideoViewport;
            if (viewport.IsEmpty || !double.IsFinite(viewport.X) || !double.IsFinite(viewport.Y)
                || !double.IsFinite(viewport.Width) || !double.IsFinite(viewport.Height)) return;
            var video = new Rect(viewport.X * ActualWidth, viewport.Y * ActualHeight, viewport.Width * ActualWidth, viewport.Height * ActualHeight);
            area.Intersect(video);
        }
        if (area.IsEmpty || area.Width < 2 || area.Height < 2) return;
        double width = area.Width * (o.MaxWidthPercentage / 100);
        area = new Rect(area.Left + (area.Width - width) / 2, area.Top, width, area.Height);
        double scale = SubtitlesRenderStyle.GetViewScale(ActualWidth);
        double stroke = o.OutlineThickness * scale, padding = Math.Max(8, stroke + 2);
        double textWidth = Math.Max(1, area.Width - 2 * padding);
        bool formatCaptions = IsWebVtt && o.FormatWebVttCaptions;
        string displayText = formatCaptions ? speakerPrefix.Replace(Text, "$1–") : Text;
        var text = new FormattedText(displayText, CultureInfo.CurrentUICulture, FlowDirection,
            new Typeface(new FontFamily(o.FontFamily), o.Italic ? FontStyles.Italic : FontStyles.Normal, o.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            o.FontSize * scale, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { TextAlignment = TextAlignment.Center, MaxTextWidth = textWidth, MaxTextHeight = Math.Max(1, area.Height - 2 * padding), Trimming = TextTrimming.CharacterEllipsis };
        if (formatCaptions && !o.Italic)
            ItalicizeCaptionAnnotations(text, displayText);

        layout = text;
        geometry = text.BuildGeometry(new Point()); geometry.Freeze();
        fill = FlyleafTextValues.Brush(o.Color);
        pen = stroke > 0 ? new Pen(FlyleafTextValues.Brush(o.OutlineColor), stroke * 2) { LineJoin = PenLineJoin.Round } : null;
        pen?.Freeze();
        inkBounds = pen == null ? geometry.Bounds : geometry.GetRenderBounds(pen);
        clip = area;
        origin = new Point(area.Left + (area.Width - textWidth) / 2,
            Math.Max(area.Top + padding, area.Bottom - Math.Max(padding, o.BottomOffset * scale) - text.Height));
    }

    static void ItalicizeCaptionAnnotations(FormattedText text, ReadOnlySpan<char> displayText)
    {
        foreach (var annotation in captionAnnotation.EnumerateMatches(displayText))
        {
            var before = displayText[..annotation.Index];
            var linePrefix = before[(before.LastIndexOfAny('\r', '\n') + 1)..].Trim();
            var after = displayText[(annotation.Index + annotation.Length)..];
            int lineEnd = after.IndexOfAny('\r', '\n');
            var lineSuffix = (lineEnd < 0 ? after : after[..lineEnd]).Trim();
            // A bracketed label before dialogue on the same line can be a speaker name.
            if ((linePrefix.IsEmpty || linePrefix.SequenceEqual("–")) &&
                !lineSuffix.IsEmpty && lineSuffix[0] is not ('[' or '［'))
                continue;

            foreach (var rune in displayText.Slice(annotation.Index + 1, annotation.Length - 2).EnumerateRunes())
            {
                if (!Rune.IsLetter(rune)) continue;
                text.SetFontStyle(FontStyles.Italic, annotation.Index, annotation.Length);
                break;
            }
        }
    }
}
