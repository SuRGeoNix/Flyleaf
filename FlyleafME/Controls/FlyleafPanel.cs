using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Flyleaf.Controls.WPF;

public enum FlyleafPanelMode { Overlay, Docked, Floating }
public enum FlyleafPanelSide { Left, Right }

/// <summary>A single editor instance that can move between presentation hosts.</summary>
public sealed class FlyleafPanel : Border
{
    internal FlyleafME? OwnerElement;
    internal Window? FloatingWindow;
    internal IDisposable? ActivityHold;
    internal Rect? FloatingBounds;
    public FlyleafPanelDefinition Definition { get; }
    public FlyleafPanelContext? Context { get; private set; }
    internal WeakReference<IInputElement>? LastEditorFocus;
    readonly Button placementButton = FlyleafPanelUI.Button("");
    readonly Thumb widthGrip = new() { Width = 8, Focusable = true, Visibility = Visibility.Collapsed, ToolTip = "Drag to resize panel width" };
    FlyleafPanelSide? resizeSide;
    ContextMenu? placementMenu;
    public string Id => Definition.Id;
    public string Title => Definition.Title;
    public FlyleafPanelMode Mode { get; internal set; }
    public FlyleafPanelSide Side { get; internal set; } = FlyleafPanelSide.Right;
    public bool IsOpen { get; internal set; }
    public bool PinnedInFullscreen { get; internal set; } = true;
    public FlyleafFullscreenPanelVisibility? FullscreenVisibility { get; internal set; }
    internal bool WindowedOpen { get; set; }
    public FrameworkElement Editor { get; }
    double preferredWidth;
    internal FlyleafPanelWidths WindowedWidths { get; set; }
    internal FlyleafPanelWidths FullscreenWidths { get; set; }
    public double PreferredWidth
    {
        get => preferredWidth;
        set
        {
            if (!double.IsFinite(value) || value < Definition.MinimumWidth || value > Definition.MaximumWidth)
                throw new ArgumentOutOfRangeException(nameof(value));
            preferredWidth = value;
        }
    }

    internal double WidthFor(bool fullscreen) =>
        (fullscreen ? FullscreenWidths.For(Mode) : null) ?? WindowedWidths.For(Mode) ??
        (Mode == FlyleafPanelMode.Floating ? FloatingBounds?.Width : null) ?? PreferredWidth;

    internal void RememberWidth(bool fullscreen, double width)
    {
        width = Math.Clamp(width, Definition.MinimumWidth, Definition.MaximumWidth);
        if (fullscreen) FullscreenWidths = FullscreenWidths.With(Mode, width);
        else WindowedWidths = WindowedWidths.With(Mode, width);
    }

    internal void InitializeFullscreenWidth()
    {
        if (FullscreenWidths.For(Mode) == null) RememberWidth(true, WidthFor(false));
    }

    internal void SetResizeSide(FlyleafPanelSide? side)
    {
        resizeSide = side;
        widthGrip.Visibility = side != null ? Visibility.Visible : Visibility.Collapsed;
        DockPanel.SetDock(widthGrip, side == FlyleafPanelSide.Right ? Dock.Left : Dock.Right);
    }

    void ResizeWidth(double change)
    {
        if (resizeSide is { } side) OwnerElement?.ResizePanelWidth(this, side == FlyleafPanelSide.Left ? change : -change);
    }

    internal void AttachContext(FlyleafME owner, FlyleafPanelContext context)
    {
        var previousContext = Context;
        OwnerElement = owner;
        Context = context;
        // Preserve an app-supplied view model or DataContext binding.
        if (ReadLocalValue(DataContextProperty) == DependencyProperty.UnsetValue ||
            ReferenceEquals(ReadLocalValue(DataContextProperty), previousContext)) DataContext = context;
    }

    public FlyleafPanel(string id, string title, FrameworkElement editor)
        : this(new FlyleafPanelDefinition(id, title, _ => editor), editor) { }

    internal FlyleafPanel(FlyleafPanelDefinition definition, FrameworkElement editor)
    {
        definition.Validate();
        ArgumentNullException.ThrowIfNull(editor);
        Definition = definition;
        Editor = editor;
        Mode = definition.DefaultMode; Side = definition.DefaultSide;
        PreferredWidth = definition.PreferredWidth;
        Focusable = true;
        Editor.GotKeyboardFocus += (_, e) => LastEditorFocus = new WeakReference<IInputElement>(e.NewFocus);
        SetResourceReference(BackgroundProperty, "FlyleafME.SurfaceBrush");
        SetResourceReference(BorderBrushProperty, "FlyleafME.BorderBrush");
        BorderThickness = new Thickness(1);
        var layout = new DockPanel();
        widthGrip.SetResourceReference(StyleProperty, "FlyleafME.PanelResizeGripStyle");
        AutomationProperties.SetName(widthGrip, "Resize panel width");
        widthGrip.DragDelta += (_, e) => ResizeWidth(e.HorizontalChange);
        widthGrip.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Right)) return;
            ResizeWidth(e.Key == Key.Left ? -8 : 8);
            e.Handled = true;
        };
        layout.Children.Add(widthGrip);
        var titleRow = new DockPanel();
        var close = FlyleafPanelUI.Button("×"); close.Padding = new Thickness(8, 1, 8, 1); close.MinHeight = 28; close.ToolTip = "Close panel";
        close.Click += (_, _) => OwnerElement?.ClosePanel(this);
        DockPanel.SetDock(close, Dock.Right);
        titleRow.Children.Add(close);
        placementButton.Margin = new Thickness(0, 0, 8, 0); placementButton.MinHeight = 28; placementButton.Padding = new Thickness(8, 4, 8, 4);
        placementButton.ToolTip = "Panel placement";
        DockPanel.SetDock(placementButton, Dock.Right); titleRow.Children.Add(placementButton);
        placementButton.Click += (_, _) => ShowPlacementMenu();
        var caption = new TextBlock { Text = Title, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "FlyleafME.TextBrush");
        titleRow.Children.Add(caption);
        titleRow.Background = System.Windows.Media.Brushes.Transparent;
        titleRow.MouseLeftButtonDown += (_, e) =>
        {
            if (Mode == FlyleafPanelMode.Floating && FloatingWindow is { ResizeMode: ResizeMode.CanResize } window &&
                e.LeftButton == MouseButtonState.Pressed)
            {
                window.DragMove();
                e.Handled = true;
            }
        };
        var header = new Border { Child = titleRow, Padding = new Thickness(12, 9, 10, 9), BorderThickness = new Thickness(0, 0, 0, 1) };
        header.SetResourceReference(BorderBrushProperty, "FlyleafME.BorderBrush");
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        var editorPadding = new Thickness(12);
        if (Definition.HandlesScrolling)
        {
            if (editor is FlyleafSettingsPanel settings) settings.AlignPageScrollbar(editorPadding.Right);
            layout.Children.Add(new Border { Child = editor, Padding = editorPadding });
        }
        else layout.Children.Add(new ScrollViewer { Content = editor, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = editorPadding });
        Child = layout;
        RefreshPresentation();
        Unloaded += (_, _) => { if (placementMenu != null) placementMenu.IsOpen = false; placementMenu = null; };
        IsKeyboardFocusWithinChanged += (_, _) => OwnerElement?.UpdateHostKeyBindings();
        // Do not mark character KeyDown events handled: WPF needs them unhandled
        // to generate TextInput. Host shortcuts are disabled by the focus scope above.
        MouseMove += (_, _) => OwnerElement?.Player?.Activity.RefreshFullActive();
        MouseLeftButtonDown += (_, e) => e.Handled = true;
        MouseEnter += (_, _) =>
        {
            if (IsOpen && Mode == FlyleafPanelMode.Docked)
                ActivityHold ??= FlyleafPopupActivity.Hold(OwnerElement?.Player);
        };
        MouseLeave += (_, _) =>
        {
            if (Mode == FlyleafPanelMode.Docked) { ActivityHold?.Dispose(); ActivityHold = null; }
        };
    }

    internal void RefreshPresentation()
    {
        placementButton.Content = (Mode == FlyleafPanelMode.Overlay && Definition.FillOverlayArea ? "Player area" : Mode.ToString()) + " ▾";
    }

    void ShowPlacementMenu()
    {
        var menu = new ContextMenu { PlacementTarget = placementButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.SetResourceReference(FrameworkElement.StyleProperty, "FlyleafME.ThemeContextMenuStyle");
        void Add(string label, FlyleafPanelMode mode, FlyleafPanelSide side)
        {
            if (!Definition.Supports(mode, side)) return;
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = Mode == mode && (mode == FlyleafPanelMode.Floating || Definition.FillOverlayArea && mode == FlyleafPanelMode.Overlay || Side == side) };
            item.Click += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (OwnerElement is not { IsLoaded: true } owner) return;
                try { owner.ShowPanel(this, mode, side); }
                catch (InvalidOperationException ex) { MessageBox.Show(ex.Message, "Panel placement", MessageBoxButton.OK, MessageBoxImage.Information); }
            }));
            menu.Items.Add(item);
        }
        if (Definition.FillOverlayArea) Add("Player area", FlyleafPanelMode.Overlay, Definition.DefaultSide);
        else { Add("Overlay left", FlyleafPanelMode.Overlay, FlyleafPanelSide.Left); Add("Overlay right", FlyleafPanelMode.Overlay, FlyleafPanelSide.Right); }
        Add("Dock left", FlyleafPanelMode.Docked, FlyleafPanelSide.Left); Add("Dock right", FlyleafPanelMode.Docked, FlyleafPanelSide.Right);
        Add("Floating window", FlyleafPanelMode.Floating, FlyleafPanelSide.Right);
        if (OwnerElement is { } owner)
            owner.AddFullscreenPanelMenu(menu, this);
        placementMenu = menu; menu.IsOpen = true;
    }
}
