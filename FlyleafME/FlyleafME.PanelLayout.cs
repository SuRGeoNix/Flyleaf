using System.Windows;

namespace Flyleaf.Controls.WPF;

public sealed record FlyleafFloatingPanelBounds(double Left, double Top, double Width, double Height);

public enum FlyleafFullscreenPanelVisibility { Hidden, Open, AutoHideLeft, AutoHideRight }

/// <summary>Requested widths for each panel presentation. Missing widths use the panel's default.</summary>
public readonly record struct FlyleafPanelWidths(double? Docked, double? Overlay, double? Floating)
{
    internal double? For(FlyleafPanelMode mode) => mode switch
    {
        FlyleafPanelMode.Docked => Docked,
        FlyleafPanelMode.Overlay => Overlay,
        _ => Floating
    };

    internal FlyleafPanelWidths With(FlyleafPanelMode mode, double width) => mode switch
    {
        FlyleafPanelMode.Docked => this with { Docked = width },
        FlyleafPanelMode.Overlay => this with { Overlay = width },
        _ => this with { Floating = width }
    };

    internal FlyleafPanelWidths Normalize(FlyleafPanelDefinition definition)
    {
        double? Clamp(double? width) => width is double value && double.IsFinite(value)
            ? Math.Clamp(value, definition.MinimumWidth, definition.MaximumWidth) : null;
        return new(Clamp(Docked), Clamp(Overlay), Clamp(Floating));
    }
}

/// <summary>Presentation and geometry for a registered panel. The host owns storage.</summary>
public sealed record FlyleafPanelPlacement(string Id, FlyleafPanelMode Mode, FlyleafPanelSide Side, double Width,
    bool IsOpen, FlyleafFloatingPanelBounds? FloatingBounds = null)
{
    public bool PinnedInFullscreen { get; init; } = true;
    public FlyleafFullscreenPanelVisibility? FullscreenVisibility { get; init; }
    public FlyleafPanelWidths WindowedWidths { get; init; }
    public FlyleafPanelWidths FullscreenWidths { get; init; }
}

public partial class FlyleafME
{
    readonly Dictionary<string, FlyleafPanelPlacement> restoredPanelPlacements = new(StringComparer.Ordinal);

    /// <summary>Captures open and closed panels, including temporarily hidden docks.</summary>
    public FlyleafPanelPlacement[] CapturePanelLayout()
    {
        Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        var result = new List<FlyleafPanelPlacement>(restoredPanelPlacements.Values);
        foreach (var panel in panels.Values)
        {
            if (panel.FloatingWindow is { } window) RememberFloatingBounds(panel, window);
            if (leftDock.Content == panel) RememberDockWidth(0, IsFullScreen);
            if (rightDock.Content == panel) RememberDockWidth(4, IsFullScreen);
            var bounds = panel.FloatingBounds is { } rect
                ? new FlyleafFloatingPanelBounds(rect.Left, rect.Top, rect.Width, rect.Height) : null;
            result.Add(new(panel.Id, panel.Mode, panel.Side, panel.PreferredWidth, IsFullScreen ? panel.WindowedOpen : panel.IsOpen, bounds)
            {
                PinnedInFullscreen = panel.PinnedInFullscreen,
                FullscreenVisibility = panel.FullscreenVisibility,
                WindowedWidths = panel.WindowedWidths,
                FullscreenWidths = panel.FullscreenWidths
            });
        }
        return result.ToArray();
    }

    /// <summary>Restores registered panel placement after the control is loaded.</summary>
    public void RestorePanelLayout(IEnumerable<FlyleafPanelPlacement> placements)
    {
        Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(placements);
        if (!IsLoaded) throw new InvalidOperationException("Restore panels after the media element is loaded.");

        var occupied = new HashSet<(FlyleafPanelMode, FlyleafPanelSide)>();
        var occupiedEdges = new HashSet<FlyleafPanelSide>();
        foreach (var saved in placements)
        {
            if (saved == null || string.IsNullOrWhiteSpace(saved.Id) ||
                !panelDefinitions.TryGetValue(saved.Id, out var definition) ||
                !definition.Supports(saved.Mode, saved.Side) || panels.ContainsKey(saved.Id) ||
                restoredPanelPlacements.ContainsKey(saved.Id)) continue;
            var placement = saved with
            {
                Width = double.IsFinite(saved.Width)
                    ? Math.Clamp(saved.Width, definition.MinimumWidth, definition.MaximumWidth) : definition.PreferredWidth,
                WindowedWidths = saved.WindowedWidths.Normalize(definition),
                FullscreenWidths = saved.FullscreenWidths.Normalize(definition)
            };
            if (placement.IsOpen && placement.Mode != FlyleafPanelMode.Floating &&
                !occupied.Add((placement.Mode, placement.Mode == FlyleafPanelMode.Docked ? placement.Side : FlyleafPanelSide.Right)))
                placement = placement with { IsOpen = false };
            if (placement.FullscreenVisibility is FlyleafFullscreenPanelVisibility.AutoHideLeft or FlyleafFullscreenPanelVisibility.AutoHideRight)
            {
                var side = placement.FullscreenVisibility == FlyleafFullscreenPanelVisibility.AutoHideLeft
                    ? FlyleafPanelSide.Left : FlyleafPanelSide.Right;
                if (!SupportsAutoHide(definition, placement.Mode, side) || !occupiedEdges.Add(side))
                    placement = placement with { FullscreenVisibility = FlyleafFullscreenPanelVisibility.Hidden };
            }
            restoredPanelPlacements.TryAdd(placement.Id, placement);
        }

        foreach (var placement in restoredPanelPlacements.Values.Where(p => p.IsOpen)
            .OrderBy(p => p.Mode == FlyleafPanelMode.Docked ? 0 : 1).ToArray())
            if (IsFullScreen) GetOrCreatePanel(placement.Id);
            else ShowPanel(placement.Id);
        if (IsFullScreen) RestoreFullscreenPanels();
    }

    /// <summary>Closes panels and restores their registered placement defaults.</summary>
    public void ResetPanelLayout()
    {
        Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        CloseAllPanels();
        restoredPanelPlacements.Clear();
        foreach (var panel in panels.Values)
        {
            panel.Mode = panel.Definition.DefaultMode;
            panel.Side = panel.Definition.DefaultSide;
            panel.PreferredWidth = panel.Definition.PreferredWidth;
            panel.WindowedWidths = panel.FullscreenWidths = default;
            panel.FloatingBounds = null;
            panel.PinnedInFullscreen = true;
            panel.FullscreenVisibility = null;
            panel.WindowedOpen = false;
            panel.RefreshPresentation();
        }
        UpdateDockLayout();
    }

    /// <summary>Requested dock space including splitters, even while an overlay hides the docks.</summary>
    public (double Left, double Right) GetRequestedDockInsets() =>
        (leftDock.Content == null ? 0 : RequestedDockWidthAt(0) + leftSplitter.Width,
         rightDock.Content == null ? 0 : RequestedDockWidthAt(4) + rightSplitter.Width);

    /// <summary>Dock space that fits the given composed width if all open docks are visible.</summary>
    public (double Left, double Right) GetDockInsets(double composedWidth)
    {
        var left = leftDock.Content as FlyleafPanel;
        var right = rightDock.Content as FlyleafPanel;
        var leftSplitterWidth = left == null ? 0 : leftSplitter.Width;
        var rightSplitterWidth = right == null ? 0 : rightSplitter.Width;
        var fitted = FlyleafDockWidths.Fit(composedWidth - 400 - leftSplitterWidth - rightSplitterWidth,
            RequestedDockWidthAt(0), left?.Definition.MinimumWidth ?? 0,
            RequestedDockWidthAt(4), right?.Definition.MinimumWidth ?? 0);
        return (fitted.Left + leftSplitterWidth, fitted.Right + rightSplitterWidth);
    }
}
