using System.ComponentModel;
using System.Windows;

using FlyleafLib.MediaFramework.MediaRenderer;

namespace Flyleaf.Controls.WPF;

public partial class FlyleafME
{
    public static readonly DependencyProperty ShowInteractiveZoomProperty = DependencyProperty.Register(
        nameof(ShowInteractiveZoom), typeof(bool), typeof(FlyleafME),
        new PropertyMetadata(false, (d, _) => ((FlyleafME)d).UpdateZoomOverview()));

    /// <summary>Shows the interactive zoom overview for planar video in this view.</summary>
    public bool ShowInteractiveZoom
    {
        get => (bool)GetValue(ShowInteractiveZoomProperty);
        set => SetValue(ShowInteractiveZoomProperty, value);
    }

    FlyleafZoomOverview? zoomOverview;

    void ZoomProjectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Pano360Config.Enabled)) UpdateZoomOverview();
    }

    void UpdateZoomOverview()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(UpdateZoomOverview));
            return;
        }

        var target = overlayPlayer;
        if (disposed || !IsLoaded || !ShowInteractiveZoom || target is not { IsDisposed: false, Video.IsOpened: true } ||
            target.Renderer?.Pano360.Enabled != false)
        {
            if (zoomOverview is { } previous)
            {
                zoomOverview = null;
                overlayRoot.LayoutUpdated -= LayoutZoomOverview;
                previous.Visibility = Visibility.Collapsed;
                overlayRoot.Children.Remove(previous);
                previous.Dispose();
            }
            return;
        }

        if (zoomOverview == null)
        {
            zoomOverview = new FlyleafZoomOverview { InputHost = Host, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
            overlayRoot.Children.Add(zoomOverview);
            overlayRoot.LayoutUpdated += LayoutZoomOverview;
        }
        if (!ReferenceEquals(zoomOverview.ReplicaPlayer, target)) zoomOverview.ReplicaPlayer = target;
        LayoutZoomOverview(null, EventArgs.Empty);
    }

    void LayoutZoomOverview(object? sender, EventArgs e)
    {
        if (zoomOverview is not { } overview) return;

        const double inset = 12;
        double left = ReservedDockWidth(leftFullscreenDock), right = ReservedDockWidth(rightFullscreenDock);
        bool alignLeft = left <= right;
        if (overlayPanel is { } panel)
        {
            // A native replica HWND can cover neighboring WPF visuals regardless of Panel.ZIndex.
            double occupied = panel.ActualWidth + panel.Margin.Left + panel.Margin.Right;
            alignLeft = panel.HorizontalAlignment != HorizontalAlignment.Left;
            if (alignLeft) right = Math.Max(right, occupied);
            else left = Math.Max(left, occupied);
        }

        double top = overlayHeader.ActualHeight + inset;
        double width = Math.Floor(Math.Min(224, Math.Min(overlayRoot.ActualWidth - left - right - 2 * inset,
            (overlayRoot.ActualHeight - top - 72) * 16.0 / 9)));
        if (HasFullAreaPanel || width < 128)
        {
            overview.Visibility = Visibility.Collapsed;
            return;
        }

        overview.Width = width;
        overview.Height = Math.Round(width * 9.0 / 16);
        overview.HorizontalAlignment = alignLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        overview.Margin = new Thickness(left + inset, top, right + inset, 0);
        overview.Visibility = Visibility.Visible;

        static double ReservedDockWidth(FrameworkElement? dock)
            => dock is { IsVisible: true } ? dock.ActualWidth : 0;
    }
}
