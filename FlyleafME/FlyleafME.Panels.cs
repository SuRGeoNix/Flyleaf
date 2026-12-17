using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;
using System.Windows.Threading;

namespace Flyleaf.Controls.WPF;

public partial class FlyleafME
{
    public void ShowPanel(FlyleafPanel panel, FlyleafPanelMode mode = FlyleafPanelMode.Overlay,
        FlyleafPanelSide side = FlyleafPanelSide.Right) => ShowRequestedPanel(panel, mode, side);

    void ShowPanelCore(FlyleafPanel panel, FlyleafPanelMode mode, FlyleafPanelSide side)
    {
        Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(panel);
        if (!IsLoaded) throw new InvalidOperationException("Show panels after the media element is loaded.");
        if (panel.OwnerElement != null && !ReferenceEquals(panel.OwnerElement, this))
            throw new InvalidOperationException("A panel belongs to one media element.");
        if (panels.TryGetValue(panel.Id, out var existing) && !ReferenceEquals(existing, panel))
            throw new InvalidOperationException("A panel ID must identify one editor instance.");
        if (!panel.Definition.Supports(mode, side))
            throw new InvalidOperationException("This panel does not support that presentation or side.");
        var ownerWindow = Window.GetWindow(this);
        if (mode == FlyleafPanelMode.Floating && ownerWindow == null)
            throw new InvalidOperationException("A floating panel requires an owner window.");
        if (panelDefinitions.TryGetValue(panel.Id, out var registered) && !ReferenceEquals(registered, panel.Definition))
            throw new InvalidOperationException("Panel ID is registered with a different definition.");
        if (!switchingPanelLayout) ViewportLayoutChanging?.Invoke(this, EventArgs.Empty);
        panelDefinitions.TryAdd(panel.Id, panel.Definition);
        panels[panel.Id] = panel;
        if (panel.Context == null || panel.Context.MediaElement == null)
            panel.AttachContext(this, new FlyleafPanelContext(this, panel.Id));
        ClosePanelCore(panel, false, updateLayout: false);
        panel.Mode = mode; panel.Side = side;
        if (IsFullScreen && mode != FlyleafPanelMode.Floating) panel.InitializeFullscreenWidth();
        panel.RefreshPresentation();
        if (mode == FlyleafPanelMode.Overlay && overlayPanel != null) ReplaceVisiblePanel(overlayPanel);
        var dock = side == FlyleafPanelSide.Left ? leftDock : rightDock;
        if (mode == FlyleafPanelMode.Docked && dock.Content is FlyleafPanel occupied) ReplaceVisiblePanel(occupied);
        panel.IsOpen = true;
        panel.Width = double.NaN;
        panel.Height = double.NaN;
        panel.Margin = new Thickness(0);
        panel.HorizontalAlignment = HorizontalAlignment.Stretch;
        panel.VerticalAlignment = VerticalAlignment.Stretch;
        panel.SetResizeSide(mode == FlyleafPanelMode.Overlay && !panel.Definition.FillOverlayArea ? side : null);
        if (mode == FlyleafPanelMode.Docked)
        {
            dock.Content = panel;
            ApplyDockWidth(panel);
        }
        else if (mode == FlyleafPanelMode.Overlay)
        {
            overlayPanel = panel;
            if (panel.Definition.FillOverlayArea)
                UpdateFullAreaPanelBounds();
            else
            {
                panel.Margin = new Thickness(12, 54, 12, 120);
                panel.HorizontalAlignment = side == FlyleafPanelSide.Left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                UpdateOverlayPanelWidth();
            }
            overlayPanels.Children.Add(panel);
            panel.ActivityHold = FlyleafPopupActivity.Hold(Player);
        }
        else ShowFloatingPanel(panel, ownerWindow!);
        UpdateDockLayout();
        RestorePanelFocus(panel);
        UpdateHostKeyBindings();
    }

    void ReplaceVisiblePanel(FlyleafPanel panel)
    {
        if (IsFullScreen && !switchingPanelLayout) panel.FullscreenVisibility = FlyleafFullscreenPanelVisibility.Hidden;
        ClosePanelCore(panel, false, updateLayout: false);
    }

    void ShowFloatingPanel(FlyleafPanel panel, Window ownerWindow, FlyleafPanelSide? revealEdge = null)
    {
        var window = new Window
        {
            Title = panel.Title, Owner = ownerWindow, ShowInTaskbar = false,
            WindowStyle = WindowStyle.None, ResizeMode = revealEdge == null ? ResizeMode.CanResize : ResizeMode.NoResize,
            Width = panel.WidthFor(revealEdge != null), Height = panel.Definition.PreferredFloatingHeight,
            ShowActivated = revealEdge == null,
            MinWidth = panel.Definition.MinimumWidth, MaxWidth = panel.Definition.MaximumWidth,
            MinHeight = revealEdge == null ? panel.Definition.MinimumFloatingHeight : 0,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel
        };
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(revealEdge == null ? 6 : 0),
            GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        window.SetResourceReference(Window.BackgroundProperty, "FlyleafME.SurfaceBrush");
        window.SetResourceReference(Window.ForegroundProperty, "FlyleafME.TextBrush");
        window.Resources.MergedDictionaries.Add(Resources);
        if (revealEdge is { } edge)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            PositionFullscreenFloatingPanel(window, panel, edge);
        }
        else if (panel.FloatingBounds is Rect bounds && ValidFloatingBounds(bounds, window))
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = bounds.Left; window.Top = bounds.Top; window.Height = bounds.Height;
        }
        panel.FloatingWindow = window;
        window.Closing += (_, _) =>
        {
            // Capture normal bounds before WPF tears down the HWND.
            RememberFloatingBounds(panel, window);
        };
        window.Closed += (_, _) =>
        {
            window.Content = null;
            if (ReferenceEquals(panel.FloatingWindow, window))
            {
                panel.FloatingWindow = null;
                ClosePanel(panel);
            }
            UpdateHostKeyBindings();
        };
        if (revealEdge == null) window.Loaded += (_, _) => FloatingPanelBounds.KeepOnScreen(window);
        window.Activated += (_, _) => panel.ActivityHold ??= FlyleafPopupActivity.Hold(Player);
        window.Deactivated += (_, _) => { panel.ActivityHold?.Dispose(); panel.ActivityHold = null; };
        try { window.Show(); }
        catch
        {
            // Never leave the editor parented to an unshown or failed window.
            window.Content = null;
            panel.FloatingWindow = null;
            panel.IsOpen = false;
            panel.ActivityHold?.Dispose(); panel.ActivityHold = null;
            window.Close();
            UpdateHostKeyBindings();
            UpdateDockLayout();
            throw;
        }
    }

    public void ClosePanel(FlyleafPanel panel)
    {
        if (panel.OwnerElement != this) return;
        if (IsFullScreen) panel.FullscreenVisibility = FlyleafFullscreenPanelVisibility.Hidden;
        ClosePanelCore(panel, true);
    }

    void UpdateFullAreaPanelBounds()
    {
        if (overlayPanel is not { Definition.FillOverlayArea: true } panel) return;
        panel.Width = double.NaN;
        panel.HorizontalAlignment = HorizontalAlignment.Stretch;
        panel.Margin = new Thickness(0, overlayHeader.Content != null ? overlayHeader.ActualHeight : 0, 0, 0);
    }

    void ClosePanelCore(FlyleafPanel panel, bool restoreFocus, bool updateLayout = true)
    {
        Dispatcher.VerifyAccess();
        if (panel.OwnerElement != this) return;
        if (updateLayout && panel.IsOpen) ViewportLayoutChanging?.Invoke(this, EventArgs.Empty);
        if (ReferenceEquals(overlayPanel, panel))
        {
            overlayPanels.Children.Remove(panel); overlayPanel = null;
        }
        leftFullscreenDock.Detach(panel);
        rightFullscreenDock.Detach(panel);
        DetachDock(leftDock, 0, panel);
        DetachDock(rightDock, 4, panel);
        if (panel.FloatingWindow is Window window)
        {
            RememberFloatingBounds(panel, window);
            panel.FloatingWindow = null;
            window.Content = null;
            window.Close();
        }
        panel.ActivityHold?.Dispose(); panel.ActivityHold = null;
        panel.SetResizeSide(null);
        panel.IsOpen = false;
        if (restoreFocus) FocusPlayback();
        UpdateHostKeyBindings();
        if (updateLayout) UpdateDockLayout();
    }

    void DetachDock(ContentControl dock, int columnIndex, FlyleafPanel panel)
    {
        if (!ReferenceEquals(dock.Content, panel)) return;
        if (!switchingPanelLayout) RememberDockWidth(columnIndex, IsFullScreen);
        dock.Content = null;
    }

    void RememberDockWidth(int index, bool fullscreen)
    {
        if ((index == 0 ? leftDock.Content : rightDock.Content) is not FlyleafPanel panel) return;
        double width = RequestedDockWidthAt(index);
        if (width != panel.WidthFor(fullscreen)) panel.RememberWidth(fullscreen, width);
    }

    void ApplyDockWidth(FlyleafPanel panel) =>
        dockLayout.ColumnDefinitions[panel.Side == FlyleafPanelSide.Left ? 0 : 4].Width = new GridLength(panel.WidthFor(IsFullScreen));

    void UpdateOverlayPanelWidth()
    {
        if (overlayPanel is { Definition.FillOverlayArea: false } panel)
            panel.Width = Math.Min(panel.WidthFor(IsFullScreen), OverlayWidthLimit());
    }

    double OverlayWidthLimit() => Math.Max(180, overlayRoot.ActualWidth - 24);

    internal void ResizePanelWidth(FlyleafPanel panel, double change)
    {
        if (!panel.IsOpen || !double.IsFinite(change) || change == 0) return;
        double available = ReferenceEquals(panel, overlayPanel) ? OverlayWidthLimit() : FullscreenWidthLimit();
        double max = Math.Min(panel.Definition.MaximumWidth, available);
        if (max < panel.Definition.MinimumWidth) return;
        double current = panel.FloatingWindow?.ActualWidth ?? panel.ActualWidth;
        double width = Math.Clamp(current + change, panel.Definition.MinimumWidth, max);
        if (width == current) return;
        panel.RememberWidth(IsFullScreen, width);
        if (ReferenceEquals(panel, overlayPanel)) UpdateOverlayPanelWidth();
        else if (IsFullScreen) UpdateFullscreenPanelWidths();
    }

    static bool ValidFloatingBounds(Rect bounds, Window window) => !bounds.IsEmpty &&
        FloatingPanelBounds.IsValid(bounds.Left, bounds.Top, bounds.Width, bounds.Height, window.MinWidth, window.MinHeight);

    static void RememberFloatingBounds(FlyleafPanel panel, Window window)
    {
        if (window.ResizeMode == ResizeMode.CanResize && window.IsLoaded && ValidFloatingBounds(window.RestoreBounds, window))
        {
            if (window.RestoreBounds.Width != panel.WidthFor(false))
                panel.RememberWidth(false, window.RestoreBounds.Width);
            panel.FloatingBounds = window.RestoreBounds;
        }
    }

    void CloseAllPanels()
    {
        if (panels.Values.Any(panel => panel.IsOpen)) ViewportLayoutChanging?.Invoke(this, EventArgs.Empty);
        foreach (var panel in panels.Values.ToArray()) ClosePanelCore(panel, false, updateLayout: false);
        UpdateDockLayout();
    }

    bool viewportNotificationQueued;

    void UpdateDockLayout()
    {
        if (dockLayout.ColumnDefinitions.Count != 5) return;
        var columns = dockLayout.ColumnDefinitions;
        bool fullArea = overlayPanel?.Definition.FillOverlayArea == true;
        playbackDisplay.SetObscured(overlayPanel != null);
        UpdateFullscreenEdges(fullArea);
        if (leftDock.Content == null) { columns[0].MinWidth = 0; columns[0].Width = new GridLength(0); }
        if (rightDock.Content == null) { columns[4].MinWidth = 0; columns[4].Width = new GridLength(0); }
        leftDock.Visibility = fullArea ? Visibility.Collapsed : Visibility.Visible;
        rightDock.Visibility = fullArea ? Visibility.Collapsed : Visibility.Visible;
        bool leftVisible = !fullArea && OccupiesDock(leftDock), rightVisible = !fullArea && OccupiesDock(rightDock);
        columns[1].Width = new GridLength(leftVisible ? leftSplitter.Width : 0);
        columns[3].Width = new GridLength(rightVisible ? rightSplitter.Width : 0);
        leftSplitter.Visibility = leftVisible ? Visibility.Visible : Visibility.Collapsed;
        rightSplitter.Visibility = rightVisible ? Visibility.Visible : Visibility.Collapsed;
        PlaceHeader();
        UpdateDockLimits();
        if (!viewportNotificationQueued)
        {
            viewportNotificationQueued = true;
            // Consumers remember viewport geometry after WPF layout, rather than
            // while those dimensions still describe the previous presentation.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                viewportNotificationQueued = false;
                if (!disposed && IsLoaded) ViewportLayoutChanged?.Invoke(this, EventArgs.Empty);
            }));
        }
    }

    void UpdateDockLimits(double? availableWidth = null)
    {
        if (dockLayout.ColumnDefinitions.Count != 5) return;
        // Keep the content usable at narrow sizes; do not silently relocate panels.
        var left = OccupiesDock(leftDock) ? (FlyleafPanel)leftDock.Content : null;
        var right = OccupiesDock(rightDock) ? (FlyleafPanel)rightDock.Content : null;
        double budget = Math.Max(0, (availableWidth ?? ActualWidth) - 400 - (left == null ? 0 : leftSplitter.Width) - (right == null ? 0 : rightSplitter.Width));
        var fitted = FlyleafDockWidths.Fit(budget, left == null ? 0 : RequestedDockWidthAt(0), left?.Definition.MinimumWidth ?? 0,
            right == null ? 0 : RequestedDockWidthAt(4), right?.Definition.MinimumWidth ?? 0);
        foreach (int index in new[] { 0, 4 })
        {
            var column = dockLayout.ColumnDefinitions[index];
            if (HasFullAreaPanel)
            {
                column.MinWidth = 0;
                column.MaxWidth = 0;
                continue;
            }
            if ((index == 0 ? left : right) is not FlyleafPanel panel)
            { if (!double.IsPositiveInfinity(column.MaxWidth)) column.MaxWidth = double.PositiveInfinity; continue; }
            double allocated = index == 0 ? fitted.Left : fitted.Right;
            double otherAllocated = index == 0 ? fitted.Right : fitted.Left;
            // Fit oversized requests without turning the current width into the
            // splitter's growth limit. Only one splitter changes a width at once.
            double maximum = Math.Min(panel.Definition.MaximumWidth, Math.Max(allocated, budget - otherAllocated));
            double minimum = Math.Min(panel.Definition.MinimumWidth, allocated);
            if (column.MinWidth != minimum) column.MinWidth = minimum;
            if (column.MaxWidth != maximum) column.MaxWidth = maximum;
        }
    }

    void RefreshPanelThemes()
    {
        // The floating window merges this element's resources, preserving per-player appearance.
        foreach (var panel in panels.Values) panel.InvalidateVisual();
    }
}
