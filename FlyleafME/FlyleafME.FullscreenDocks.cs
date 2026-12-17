using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using static Flyleaf.Controls.WPF.FlyleafFullscreenPanelVisibility;

namespace Flyleaf.Controls.WPF;

public partial class FlyleafME
{
    readonly Grid fullscreenDockLayer = new() { ClipToBounds = true };
    FullscreenDock leftFullscreenDock = null!, rightFullscreenDock = null!;
    bool fullscreenPanelLayout, switchingPanelLayout;

    bool OccupiesDock(ContentControl dock) => dock.Content != null && ReferenceEquals(dock.Parent, dockLayout);

    static FlyleafFullscreenPanelVisibility FullscreenVisibilityFor(FlyleafFullscreenPanelVisibility? choice,
        bool windowedOpen, bool pinned, FlyleafPanelMode mode, FlyleafPanelSide side) =>
        choice is Hidden or Open or AutoHideLeft or AutoHideRight ? choice.Value :
        !windowedOpen ? Hidden : mode == FlyleafPanelMode.Docked && !pinned ? AutoHideAt(side) : Open;

    static FlyleafFullscreenPanelVisibility AutoHideAt(FlyleafPanelSide side) =>
        side == FlyleafPanelSide.Left ? AutoHideLeft : AutoHideRight;

    FlyleafFullscreenPanelVisibility FullscreenVisibilityFor(FlyleafPanel panel) =>
        FullscreenVisibilityFor(panel.FullscreenVisibility, IsFullScreen ? panel.WindowedOpen : panel.IsOpen,
            panel.PinnedInFullscreen, panel.Mode, panel.Side);

    static bool SupportsAutoHide(FlyleafPanelDefinition definition, FlyleafPanelMode mode, FlyleafPanelSide side) =>
        definition.Supports(mode, side) && !(mode == FlyleafPanelMode.Overlay && definition.FillOverlayArea);

    void ShowRequestedPanel(FlyleafPanel panel, FlyleafPanelMode mode, FlyleafPanelSide side)
    {
        Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(panel);
        if (IsFullScreen && panel.OwnerElement == this && FullscreenVisibilityFor(panel) is AutoHideLeft or AutoHideRight)
        {
            var edge = FullscreenVisibilityFor(panel) == AutoHideLeft ? leftFullscreenDock : rightFullscreenDock;
            if (SupportsAutoHide(panel.Definition, mode, edge.Side) && panel.Definition.Supports(mode, side))
            {
                if (panel.Mode != mode || panel.Side != side) ClosePanelCore(panel, false, updateLayout: false);
                panel.Mode = mode;
                panel.Side = side;
                panel.RefreshPresentation();
                UpdateDockLayout();
                if (edge.Reveal(panel))
                {
                    if (panel.FloatingWindow is { } window) window.Activate();
                    RestorePanelFocus(panel);
                    return;
                }
            }
        }
        ShowPanelCore(panel, mode, side);
        if (IsFullScreen)
        {
            panel.FullscreenVisibility = Open;
            panel.RefreshPresentation();
            UpdateDockLayout();
        }
    }

    void ChangeFullscreenPanelLayout()
    {
        if (!IsLoaded || disposed || fullscreenPanelLayout == IsFullScreen) return;
        fullscreenPanelLayout = IsFullScreen;
        switchingPanelLayout = true;
        try
        {
            RememberDockWidth(0, !IsFullScreen);
            RememberDockWidth(4, !IsFullScreen);
            var existing = panels.Values.ToArray();
            if (IsFullScreen)
            {
                foreach (var panel in existing)
                {
                    panel.WindowedOpen = panel.IsOpen;
                    if (panel.FloatingWindow is { } window) RememberFloatingBounds(panel, window);
                }
            }
            foreach (var panel in existing.Where(p => p.IsOpen))
            {
                bool keep = IsFullScreen ? FullscreenVisibilityFor(panel) == Open
                    : panel.WindowedOpen && !leftFullscreenDock.IsRevealed(panel) && !rightFullscreenDock.IsRevealed(panel);
                if (!keep) ClosePanelCore(panel, false, updateLayout: false);
                else if (panel.Mode != FlyleafPanelMode.Floating)
                {
                    if (IsFullScreen) panel.InitializeFullscreenWidth();
                    if (panel.Mode == FlyleafPanelMode.Docked) ApplyDockWidth(panel);
                    else UpdateOverlayPanelWidth();
                }
            }
            if (IsFullScreen) RestoreFullscreenPanels();
            else
            {
                foreach (var panel in panels.Values.Where(panel => panel.WindowedOpen && !panel.IsOpen)
                    .OrderBy(panel => panel.Mode == FlyleafPanelMode.Docked ? 0 : 1).ToArray())
                    ShowPanelCore(panel, panel.Mode, panel.Side);
                UpdateDockLayout();
            }
        }
        finally { switchingPanelLayout = false; }
    }

    void RestoreFullscreenPanels()
    {
        foreach (var placement in restoredPanelPlacements.Values.Where(p => p.FullscreenVisibility is Open or AutoHideLeft or AutoHideRight).ToArray())
            GetOrCreatePanel(placement.Id);
        foreach (var panel in panels.Values.Where(p => FullscreenVisibilityFor(p) == Open)
            .OrderBy(p => p.Mode == FlyleafPanelMode.Docked ? 0 : 1).ToArray())
            if (!panel.IsOpen) ShowPanelCore(panel, panel.Mode, panel.Side);
        UpdateDockLayout();
    }

    IEnumerable<string> FullscreenSlotOwners(FlyleafPanelSide side)
    {
        foreach (var panel in panels.Values)
            if (SupportsAutoHide(panel.Definition, panel.Mode, side) && FullscreenVisibilityFor(panel) == AutoHideAt(side))
                yield return panel.Id;
        foreach (var p in restoredPanelPlacements.Values)
            if (SupportsAutoHide(panelDefinitions[p.Id], p.Mode, side) &&
                FullscreenVisibilityFor(p.FullscreenVisibility, p.IsOpen, p.PinnedInFullscreen, p.Mode, p.Side) == AutoHideAt(side))
                yield return p.Id;
    }

    internal void AddFullscreenPanelMenu(ItemsControl menu, FlyleafPanel panel)
    {
        FlyleafMenuItems.Separator(menu);
        bool windowedOpen = IsFullScreen ? panel.WindowedOpen : panel.IsOpen;
        var windowed = FlyleafMenuItems.Add(menu, "Open in windowed mode", () => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded || disposed || panel.OwnerElement != this) return;
            if (!IsFullScreen) { ClosePanel(panel); return; }
            panel.FullscreenVisibility ??= FullscreenVisibilityFor(panel);
            panel.WindowedOpen = !windowedOpen;
            if (!panel.WindowedOpen || panel.Mode == FlyleafPanelMode.Floating) return;
            foreach (var other in panels.Values.Where(p => p != panel && p.WindowedOpen && p.Mode == panel.Mode &&
                (panel.Mode == FlyleafPanelMode.Overlay || p.Side == panel.Side)))
            {
                other.FullscreenVisibility ??= FullscreenVisibilityFor(other);
                other.WindowedOpen = false;
            }
        })));
        windowed.IsCheckable = true;
        windowed.IsChecked = windowedOpen;
        var fullscreen = FlyleafMenuItems.Group(menu, "Fullscreen visibility");
        var selected = FullscreenVisibilityFor(panel);
        Add("Open", Open);
        Add("Hidden", Hidden);
        foreach (var side in new[] { FlyleafPanelSide.Left, FlyleafPanelSide.Right })
        {
            if (!SupportsAutoHide(panel.Definition, panel.Mode, side)) continue;
            var other = FullscreenSlotOwners(side).FirstOrDefault(id => id != panel.Id);
            var label = side == FlyleafPanelSide.Left ? "Auto-hide left" : "Auto-hide right";
            if (other != null) label += $" (replace {panelDefinitions[other].Title})";
            Add(label, AutoHideAt(side));
        }

        void Add(string label, FlyleafFullscreenPanelVisibility value)
        {
            var item = FlyleafMenuItems.Add(fullscreen, label, () => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsLoaded && !disposed && panel.OwnerElement == this) SetPanelFullscreenVisibility(panel, value);
            })));
            item.IsCheckable = true;
            item.IsChecked = selected == value;
        }
    }

    void SetPanelFullscreenVisibility(FlyleafPanel panel, FlyleafFullscreenPanelVisibility value)
    {
        FullscreenDock? edge = value switch { AutoHideLeft => leftFullscreenDock, AutoHideRight => rightFullscreenDock, _ => null };
        if (edge != null)
        {
            foreach (var id in FullscreenSlotOwners(edge.Side).Where(id => id != panel.Id).ToArray())
            {
                if (panels.TryGetValue(id, out var other))
                {
                    other.FullscreenVisibility = Hidden;
                    other.RefreshPresentation();
                    if (IsFullScreen) ClosePanelCore(other, false, updateLayout: false);
                }
                else restoredPanelPlacements[id] = restoredPanelPlacements[id] with { FullscreenVisibility = Hidden };
            }
        }

        panel.FullscreenVisibility = value;
        panel.RefreshPresentation();
        if (!IsFullScreen) return;

        if (value == Open) ShowPanelCore(panel, panel.Mode, panel.Side);
        else ClosePanelCore(panel, value == Hidden);
        edge?.Reveal(panel);
    }

    void InitializeFullscreenDocks()
    {
        leftFullscreenDock = new(this, FlyleafPanelSide.Left);
        rightFullscreenDock = new(this, FlyleafPanelSide.Right);
        fullscreenDockLayer.Children.Add(leftFullscreenDock);
        fullscreenDockLayer.Children.Add(rightFullscreenDock);
        fullscreenDockLayer.SizeChanged += (_, _) => UpdateFullscreenPanelWidths();
        SetZIndex(fullscreenDockLayer, 15);
        overlayRoot.Children.Add(fullscreenDockLayer);
    }

    void UpdateFullscreenEdges(bool fullArea)
    {
        Update(leftFullscreenDock);
        Update(rightFullscreenDock);
        void Update(FullscreenDock edge)
        {
            FlyleafPanel? panel = IsFullScreen && IsLoaded && !disposed && !fullArea
                ? panels.Values.Where(p => SupportsAutoHide(p.Definition, p.Mode, edge.Side) &&
                    FullscreenVisibilityFor(p) == AutoHideAt(edge.Side))
                    .OrderByDescending(p => p.FullscreenVisibility.HasValue).FirstOrDefault() : null;
            edge.UpdateHost(panel);
        }
    }

    void UpdateFullscreenDockBounds()
    {
        const double padding = 12;
        double header = overlayHeader.Content == null ? 0 : overlayHeader.ActualHeight;
        double bar = osdPlaybackBar is { } playbackBar ? playbackBar.ActualHeight + playbackBar.Margin.Bottom : 0;
        var margin = new Thickness(0, header + padding, 0, bar + padding);
        if (fullscreenDockLayer.Margin != margin) fullscreenDockLayer.Margin = margin;
    }

    double FullscreenWidthLimit() => Math.Max(6, fullscreenDockLayer.ActualWidth - 6);

    void UpdateFullscreenPanelWidths()
    {
        leftFullscreenDock.UpdateWidth();
        rightFullscreenDock.UpdateWidth();
        if (!IsFullScreen || !fullscreenPanelLayout) return;
        leftFullscreenDock.UpdateFloatingBounds();
        rightFullscreenDock.UpdateFloatingBounds();
    }

    void PositionFullscreenFloatingPanel(Window window, FlyleafPanel panel, FlyleafPanelSide side)
    {
        var source = PresentationSource.FromVisual(fullscreenDockLayer);
        if (source?.CompositionTarget == null) return;
        var toDip = source.CompositionTarget.TransformFromDevice;
        var start = toDip.Transform(fullscreenDockLayer.PointToScreen(new Point()));
        var finish = toDip.Transform(fullscreenDockLayer.PointToScreen(
            new Point(fullscreenDockLayer.ActualWidth, fullscreenDockLayer.ActualHeight)));
        window.Width = Math.Max(window.MinWidth, Math.Min(panel.WidthFor(true), FullscreenWidthLimit()));
        window.Left = side == FlyleafPanelSide.Left ? start.X : Math.Max(start.X, finish.X - window.Width);
        window.Top = start.Y;
        window.Height = Math.Max(1, finish.Y - start.Y);
    }

    sealed class FullscreenDock : Border
    {
        const double EdgeWidth = 6;
        readonly FlyleafME owner;
        readonly DispatcherTimer hideDelay;
        FlyleafPanel? target, revealed;
        public FlyleafPanelSide Side { get; }
        public bool IsRevealed(FlyleafPanel panel) => ReferenceEquals(revealed, panel);
        public bool HasKeyboardFocus => revealed?.IsKeyboardFocusWithin == true || Contains(Keyboard.FocusedElement as DependencyObject);

        public FullscreenDock(FlyleafME owner, FlyleafPanelSide side)
        {
            this.owner = owner;
            Side = side;
            HorizontalAlignment = side == FlyleafPanelSide.Left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            // The layered playback window skips alpha-zero pixels in native hit testing.
            var edgeBackground = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            edgeBackground.Freeze();
            Background = edgeBackground;
            Width = EdgeWidth;
            Visibility = Visibility.Collapsed;

            hideDelay = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = TimeSpan.FromMilliseconds(300) };
            hideDelay.Tick += (_, _) =>
            {
                hideDelay.Stop();
                if (!PointerWithin && !HasKeyboardFocus && !Contains(Mouse.Captured as DependencyObject)) Hide();
            };
            MouseEnter += (_, _) => { hideDelay.Stop(); Reveal(); };
            MouseLeave += (_, _) => ScheduleHide();
            Unloaded += (_, _) => Hide();
        }

        bool PointerWithin => IsMouseOver || revealed?.IsMouseOver == true || Contains(Mouse.DirectlyOver as DependencyObject);

        public void UpdateHost(FlyleafPanel? panel)
        {
            if (!ReferenceEquals(target, panel)) Hide();
            target = panel;
            Visibility = panel != null ? Visibility.Visible : Visibility.Collapsed;
            UpdateWidth();
        }

        public bool Reveal(FlyleafPanel? requested = null)
        {
            if (target is not { } panel || requested != null && !ReferenceEquals(panel, requested)) return false;
            if (Visibility != Visibility.Visible) return false;
            if (revealed != null) return true;
            var window = Window.GetWindow(owner);
            if (panel.Mode == FlyleafPanelMode.Floating && window == null) return false;
            (Side == FlyleafPanelSide.Left ? owner.rightFullscreenDock : owner.leftFullscreenDock).Hide();
            owner.ClosePanelCore(panel, false, updateLayout: false);
            revealed = panel;
            panel.IsOpen = true;
            panel.Width = panel.Height = double.NaN;
            panel.Margin = new Thickness(0);
            panel.HorizontalAlignment = HorizontalAlignment.Stretch;
            panel.VerticalAlignment = VerticalAlignment.Stretch;
            panel.InitializeFullscreenWidth();
            panel.SetResizeSide(Side);
            panel.MouseEnter += PanelMouseEnter;
            panel.MouseLeave += PanelMouseLeave;
            panel.PreviewKeyDown += PanelPreviewKeyDown;
            InputManager.Current.PostProcessInput += ObserveInteraction;
            try
            {
                if (panel.Mode == FlyleafPanelMode.Floating) owner.ShowFloatingPanel(panel, window!, Side);
                else Child = panel;
            }
            catch { Detach(panel); panel.IsOpen = false; throw; }
            UpdateWidth();
            ScheduleHide();
            owner.UpdateHostKeyBindings();
            return true;
        }

        public bool Hide()
        {
            if (revealed is not { } panel) return false;
            owner.ClosePanelCore(panel, false, updateLayout: false);
            return true;
        }

        public void Detach(FlyleafPanel panel)
        {
            if (!ReferenceEquals(revealed, panel)) return;
            revealed = null;
            hideDelay.Stop();
            panel.MouseEnter -= PanelMouseEnter;
            panel.MouseLeave -= PanelMouseLeave;
            panel.PreviewKeyDown -= PanelPreviewKeyDown;
            InputManager.Current.PostProcessInput -= ObserveInteraction;
            Child = null;
            UpdateWidth();
        }

        public void UpdateWidth() => Width = Child is FlyleafPanel panel
            ? Math.Min(panel.WidthFor(true), owner.FullscreenWidthLimit())
            : EdgeWidth;

        public void UpdateFloatingBounds()
        {
            if (revealed is { FloatingWindow: { } window } panel)
                owner.PositionFullscreenFloatingPanel(window, panel, Side);
        }

        void PanelMouseEnter(object sender, MouseEventArgs e) => hideDelay.Stop();
        void PanelMouseLeave(object sender, MouseEventArgs e) => ScheduleHide();
        void PanelPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || !Hide()) return;
            owner.FocusPlayback();
            e.Handled = true;
        }

        void ScheduleHide()
        {
            hideDelay.Stop();
            if (revealed != null) hideDelay.Start();
        }

        void ObserveInteraction(object sender, ProcessInputEventArgs e)
        {
            var input = e.StagingItem.Input;
            if (input.RoutedEvent == Mouse.PreviewMouseDownEvent && !PointerWithin)
                Hide();
            else if (input.RoutedEvent == Mouse.LostMouseCaptureEvent || input.RoutedEvent == Keyboard.LostKeyboardFocusEvent)
                ScheduleHide();
        }

        bool Contains(DependencyObject? element)
        {
            if (revealed == null) return false;
            while (element != null)
            {
                if (element == this || element == revealed || element == revealed.FloatingWindow) return true;
                element = element switch
                {
                    ContextMenu menu => menu.PlacementTarget,
                    Popup popup => popup.PlacementTarget,
                    FrameworkElement { Parent: { } parent } => parent,
                    FrameworkContentElement content => content.Parent,
                    Visual or Visual3D => VisualTreeHelper.GetParent(element),
                    _ => null
                };
            }
            return false;
        }
    }
}
