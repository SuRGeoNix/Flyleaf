using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

using FlyleafLib.MediaFramework.MediaRenderer;
using FlyleafLib.MediaPlayer;

namespace FlyleafLib.Controls.WPF;

/// <summary>Shows a fitted replica of a player and pans its primary view by dragging the visible region.</summary>
public sealed class FlyleafZoomOverview : FlyleafHost
{
    static readonly Rect SurfaceBounds = new(0, 0, 1, 1);
    readonly Canvas canvas = new() { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), ClipToBounds = true };
    readonly Rectangle region = new()
    {
        Fill = new SolidColorBrush(Color.FromArgb(36, 255, 215, 0)), Stroke = Brushes.Gold,
        StrokeThickness = 2, Visibility = Visibility.Collapsed, IsHitTestVisible = false
    };
    readonly HashSet<Window> inputWindows = [];
    FlyleafHost inputHost;
    Player observedPlayer;
    Renderer observedRenderer;
    VideoOutput observedOutput;
    int refreshPending;
    Drag drag;
    Rect regionBounds = Rect.Empty;

    sealed record Drag(Window Window, Point Start, Rect Viewport, Size PictureSize, Point Pan);

    /// <summary>The primary host whose video windows can also receive pointer input over this overview.</summary>
    public FlyleafHost InputHost
    {
        get => inputHost;
        set
        {
            if (ReferenceEquals(inputHost, value)) return;
            DetachInput();
            inputHost = value;
            if (IsLoaded && !Disposed) AttachInput();
        }
    }

    public FlyleafZoomOverview()
    {
        KeyBindings = OpenOnDrop = SwapOnDrop = ToggleFullScreenOnDoubleClick =
            PanMoveOnCtrl = PanRotateOnShiftWheel = PanZoomOnCtrlWheel = AvailableWindows.None;
        AttachedDragMove = AttachedDragMoveOptions.None;
        VideoBackground = Brushes.Black;

        var content = new Grid();
        canvas.Children.Add(region);
        content.Children.Add(canvas);
        content.Children.Add(new Border { BorderBrush = Brushes.White, BorderThickness = new Thickness(1), IsHitTestVisible = false });
        Content = content;

        Loaded += (_, _) => { AttachInput(); Observe(); };
        Unloaded += (_, _) => { DetachInput(); StopObserving(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) EndDrag(); };
        canvas.SizeChanged += (_, _) => { EndDrag(); QueueRefresh(); };
    }

    void AttachInput()
    {
        SurfaceCreated += InputWindowCreated;
        OverlayCreated += InputWindowCreated;
        if (inputHost != null)
        {
            inputHost.SurfaceCreated += InputWindowCreated;
            inputHost.OverlayCreated += InputWindowCreated;
        }
        InputWindowCreated(this, EventArgs.Empty);
        if (inputHost != null) InputWindowCreated(inputHost, EventArgs.Empty);
    }

    void InputWindowCreated(object sender, EventArgs e)
    {
        var host = (FlyleafHost)sender;
        AddInputWindow(host.Surface);
        AddInputWindow(host.Overlay);
        AddInputWindow(host.Owner);
    }

    void AddInputWindow(Window window)
    {
        if (window == null || !inputWindows.Add(window)) return;
        window.PreviewMouseDown += StartDrag;
        window.PreviewMouseMove += MoveDrag;
        window.PreviewMouseUp += FinishDrag;
        window.LostMouseCapture += LostDragCapture;
        window.AddHandler(Mouse.QueryCursorEvent, new QueryCursorEventHandler(QueryDragCursor), handledEventsToo: true);
    }

    void DetachInput()
    {
        EndDrag();
        SurfaceCreated -= InputWindowCreated;
        OverlayCreated -= InputWindowCreated;
        if (inputHost != null)
        {
            inputHost.SurfaceCreated -= InputWindowCreated;
            inputHost.OverlayCreated -= InputWindowCreated;
        }
        foreach (var window in inputWindows)
        {
            window.PreviewMouseDown -= StartDrag;
            window.PreviewMouseMove -= MoveDrag;
            window.PreviewMouseUp -= FinishDrag;
            window.LostMouseCapture -= LostDragCapture;
            window.RemoveHandler(Mouse.QueryCursorEvent, new QueryCursorEventHandler(QueryDragCursor));
        }
        inputWindows.Clear();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (IsLoaded && (e.Property == ReplicaPlayerProperty || e.Property == ReplicaOutputProperty))
            Observe();
    }

    void Observe()
    {
        var player = ReplicaPlayer;
        var renderer = player?.Renderer;
        var output = ReplicaOutput;
        if (ReferenceEquals(observedPlayer, player) && ReferenceEquals(observedRenderer, renderer) && ReferenceEquals(observedOutput, output))
            return;

        StopObserving();
        observedPlayer = player;
        observedRenderer = renderer;
        observedOutput = output;
        if (player != null) player.Video.PropertyChanged += Video_PropertyChanged;
        if (renderer != null) renderer.ViewportChanged += Renderer_ViewportChanged;
        if (output != null) output.PropertyChanged += Output_PropertyChanged;
        QueueRefresh();
    }

    void StopObserving()
    {
        EndDrag();
        if (observedPlayer != null) observedPlayer.Video.PropertyChanged -= Video_PropertyChanged;
        if (observedRenderer != null) observedRenderer.ViewportChanged -= Renderer_ViewportChanged;
        if (observedOutput != null) observedOutput.PropertyChanged -= Output_PropertyChanged;
        observedPlayer = null;
        observedRenderer = null;
        observedOutput = null;
    }

    void Renderer_ViewportChanged(object sender, EventArgs e) => QueueRefresh();
    void Video_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Video.IsOpened) or nameof(Video.Stream)) QueueRefresh();
    }
    void Output_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoOutput.Viewport)) QueueRefresh();
    }

    void QueueRefresh()
    {
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref refreshPending, 1) != 0)
            return;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            Interlocked.Exchange(ref refreshPending, 0);
            if (IsLoaded) RefreshRegion();
        }));
    }

    Rect MainViewport() => observedPlayer?.Video.Stream is { } stream ? observedRenderer.GetVideoViewport(stream) : Rect.Empty;
    Rect OverviewPicture()
    {
        if (observedOutput == null) return Rect.Empty;
        var view = observedOutput.Viewport;
        var dpi = VisualTreeHelper.GetDpi(canvas);
        return new Rect(view.X / dpi.DpiScaleX, view.Y / dpi.DpiScaleY, view.Width / dpi.DpiScaleX, view.Height / dpi.DpiScaleY);
    }

    void RefreshRegion()
    {
        var viewport = MainViewport();
        regionBounds = ProjectViewport(viewport, OverviewPicture());
        if (regionBounds.IsEmpty)
        {
            EndDrag();
            region.Visibility = Visibility.Collapsed;
            return;
        }

        Canvas.SetLeft(region, regionBounds.X);
        Canvas.SetTop(region, regionBounds.Y);
        region.Width = regionBounds.Width;
        region.Height = regionBounds.Height;
        region.Visibility = Visibility.Visible;
    }

    static Rect ProjectViewport(Rect viewport, Rect picture)
    {
        var visible = Rect.Intersect(viewport, SurfaceBounds);
        if (visible.IsEmpty || visible.Width <= 0 || visible.Height <= 0 || picture.IsEmpty || picture.Width <= 0 || picture.Height <= 0)
            return Rect.Empty;
        return new Rect(picture.X + picture.Width * (visible.X - viewport.X) / viewport.Width,
            picture.Y + picture.Height * (visible.Y - viewport.Y) / viewport.Height,
            picture.Width * visible.Width / viewport.Width,
            picture.Height * visible.Height / viewport.Height);
    }

    void StartDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || Keyboard.Modifiers != ModifierKeys.None ||
            !HitDragRegion((Window)sender, e, out var point))
            return;

        var picture = OverviewPicture();
        var viewport = MainViewport();
        var window = (Window)sender;
        if (viewport.IsEmpty || picture.IsEmpty || picture.Width <= 0 || picture.Height <= 0 || !window.CaptureMouse())
            return;

        drag = new(window, point, viewport, picture.Size, new Point(observedRenderer.PanXOffset, observedRenderer.PanYOffset));
        observedPlayer.Activity.RefreshFullActive();
        e.Handled = true;
    }

    void MoveDrag(object sender, MouseEventArgs e)
    {
        if (drag is not { } start || !ReferenceEquals(sender, start.Window) || e.LeftButton != MouseButtonState.Pressed ||
            !TryGetCanvasPosition(start.Window, e, out var point))
            return;
        var delta = point - start.Start;
        if (start.Viewport.Width > 1)
            observedRenderer.PanXOffset = PanAxis(start.Pan.X, start.Viewport.X, start.Viewport.Width, delta.X / start.PictureSize.Width);
        if (start.Viewport.Height > 1)
            observedRenderer.PanYOffset = PanAxis(start.Pan.Y, start.Viewport.Y, start.Viewport.Height, delta.Y / start.PictureSize.Height);
        observedPlayer.Activity.RefreshFullActive();
        e.Handled = true;
    }

    void FinishDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !ReferenceEquals(drag?.Window, sender)) return;
        EndDrag();
        e.Handled = true;
    }

    void LostDragCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(drag?.Window, e.OriginalSource)) drag = null;
    }

    void QueryDragCursor(object sender, QueryCursorEventArgs e)
    {
        if (!ReferenceEquals(drag?.Window, sender) &&
            (Keyboard.Modifiers != ModifierKeys.None || !HitDragRegion((Window)sender, e, out _))) return;
        observedPlayer.Activity.RefreshFullActive();
        e.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    bool HitDragRegion(Window source, MouseEventArgs e, out Point point)
    {
        point = default;
        if (Disposed || !IsVisible || regionBounds.IsEmpty || !TryGetCanvasPosition(source, e, out point) ||
            !new Rect(canvas.RenderSize).Contains(point) || !regionBounds.Contains(point))
            return false;
        var viewport = MainViewport();
        return !viewport.IsEmpty && (viewport.Width > 1 || viewport.Height > 1);
    }

    bool TryGetCanvasPosition(Window source, MouseEventArgs e, out Point point)
    {
        point = default;
        if (PresentationSource.FromVisual(canvas) == null || PresentationSource.FromVisual(source) == null) return false;
        // WPF's mouse event belongs to the HWND that was hit, which may be the primary host.
        point = canvas.PointFromScreen(source.PointToScreen(e.GetPosition(source)));
        return true;
    }

    static double PanAxis(double pan, double origin, double extent, double pictureDelta)
        => pictureDelta == 0 ? pan : pan + Math.Clamp(origin - pictureDelta * extent, 1 - extent, 0) - origin;

    void EndDrag()
    {
        var window = drag?.Window;
        drag = null;
        if (window?.IsMouseCaptured == true) window.ReleaseMouseCapture();
    }
}
