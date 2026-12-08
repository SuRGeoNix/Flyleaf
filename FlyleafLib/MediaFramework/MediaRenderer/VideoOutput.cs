using System.Windows;

using Vortice.DXGI;
using Viewport = Vortice.Mathematics.Viewport;

namespace FlyleafLib.MediaFramework.MediaRenderer;

/// <summary>A secondary video view of a player's current frame on the player's D3D11 device.</summary>
public sealed class VideoOutput : NotifyPropertyChanged, IDisposable
{
    readonly Renderer renderer;
    internal readonly SwapChain Chain;
    internal bool IsVisible = true;
    internal bool Disposed;
    internal CornerRadius CornerRadius { get; private set; }
    internal bool? FailedHdrMode;
    internal (float X, float Y) CompositionScale = (1, 1);
    internal bool CompositionScaleChanged;
    double zoom = 100;
    Point zoomCenter = new(0.5, 0.5);
    double panX, panY;
    AspectRatio aspectRatio = AspectRatio.Keep;
    bool originalSize;
    Viewport viewport;
    Rect visibleRegion = Rect.Empty;
    double sourceAspectRatio;

    internal VideoOutput(Renderer renderer)
    {
        this.renderer = renderer;
        Chain = new(renderer, this);
    }

    public double Zoom { get => zoom; set => Change(ref zoom, ClampZoom(value)); }
    public Point ZoomCenter { get => zoomCenter; set { if (ValidPoint(value)) Change(ref zoomCenter, value); } }
    public double PanXOffset { get => panX; set { if (double.IsFinite(value)) Change(ref panX, Math.Clamp(value, -10, 10)); } }
    public double PanYOffset { get => panY; set { if (double.IsFinite(value)) Change(ref panY, Math.Clamp(value, -10, 10)); } }
    public AspectRatio AspectRatio { get => aspectRatio; set => Change(ref aspectRatio, value); }
    public bool OriginalSize { get => originalSize; set => Change(ref originalSize, value); }
    public Viewport Viewport { get { lock (renderer.OutputSync) return viewport; } }
    public double SourceAspectRatio => Volatile.Read(ref sourceAspectRatio);

    /// <summary>The visible portion of the oriented, cropped picture in normalized picture coordinates.</summary>
    public Rect VisibleRegion { get { lock (renderer.OutputSync) return visibleRegion; } }

    public void Attach(nint hwnd)
    {
        lock (renderer.lockDevice)
        lock (renderer.OutputSync)
        {
            if (Disposed)
                return;

            Chain.Setup(hwnd);
            Chain.SetClip();
            FailedHdrMode = null;
            renderer.UpdateOutputLatency();
        }
        renderer.RenderRequest();
    }

    /// <summary>The callback owns the swap-chain reference it receives. Null clears the target.</summary>
    public void AttachWinUI(Action<IDXGISwapChain2> callback)
    {
        lock (renderer.lockDevice)
        lock (renderer.OutputSync)
        {
            if (Disposed)
                return;

            Chain.SetupWinUI(callback);
            FailedHdrMode = null;
            CompositionScaleChanged = true;
            renderer.UpdateOutputLatency();
        }
        renderer.RenderRequest();
    }

    public void Detach()
    {
        lock (renderer.lockDevice)
        lock (renderer.OutputSync)
        {
            Chain.Dispose(rendererFrame: false);
            UpdateViewport(default, 0, 0, 0);
            renderer.UpdateOutputLatency();
        }
    }

    public void Resize(int pixelWidth, int pixelHeight, float compositionScaleX = 1, float compositionScaleY = 1)
    {
        if (!(compositionScaleX > 0) || !(compositionScaleY > 0) ||
            !float.IsFinite(compositionScaleX) || !float.IsFinite(compositionScaleY))
            return;

        lock (renderer.OutputSync)
        {
            var scale = (compositionScaleX, compositionScaleY);
            if (Disposed || (CompositionScale == scale && Chain.RequestedWidth == pixelWidth && Chain.RequestedHeight == pixelHeight &&
                Chain.CanPresent == (pixelWidth > 0 && pixelHeight > 0)))
                return;

            CompositionScaleChanged |= CompositionScale != scale;
            CompositionScale = scale;
            Chain.Resize(pixelWidth, pixelHeight);
            if (pixelWidth <= 0 || pixelHeight <= 0)
                UpdateViewport(default, 0, 0, 0);
        }
        renderer.RenderRequest();
    }

    public void SetVisible(bool visible)
    {
        lock (renderer.OutputSync)
        {
            if (Disposed || IsVisible == visible)
                return;
            IsVisible = visible;
        }
        renderer.RenderRequest();
    }

    public void SetCornerRadius(CornerRadius value)
    {
        lock (renderer.lockDevice)
        lock (renderer.OutputSync)
        {
            if (Disposed || CornerRadius == value)
                return;
            CornerRadius = value;
            Chain.SetClip();
        }
    }

    public void ZoomIn(Point pixel) => ZoomAt(pixel, renderer.Config.Video.ZoomOffset);
    public void ZoomOut(Point pixel) => ZoomAt(pixel, -renderer.Config.Video.ZoomOffset);

    /// <summary>Sets both pan offsets as fractions of the output surface size.</summary>
    public void SetPan(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return;
        x = Math.Clamp(x, -10, 10);
        y = Math.Clamp(y, -10, 10);
        lock (renderer.OutputSync)
        {
            if (Disposed || (panX == x && panY == y))
                return;
            panX = x;
            panY = y;
        }
        Raise(nameof(PanXOffset));
        Raise(nameof(PanYOffset));
        renderer.RenderRequest();
    }

    void ZoomAt(Point pixel, double delta)
    {
        if (!ValidPoint(pixel))
            return;

        lock (renderer.OutputSync)
        {
            if (Disposed)
                return;

            int width = Chain.RequestedWidth, height = Chain.RequestedHeight;
            var before = renderer.GetOutputViewport(this, width, height, out _);
            zoom = ClampZoom(zoom + delta);
            var after = renderer.GetOutputViewport(this, width, height, out _);

            // Correct pan so the same picture point remains under the pointer.
            if (width > 0 && height > 0 && before.Width > 0 && before.Height > 0 &&
                pixel.X >= before.X && pixel.X < before.X + before.Width &&
                pixel.Y >= before.Y && pixel.Y < before.Y + before.Height)
            {
                panX = Math.Clamp(panX + (pixel.X - after.X - (pixel.X - before.X) * after.Width / before.Width) / width, -10, 10);
                panY = Math.Clamp(panY + (pixel.Y - after.Y - (pixel.Y - before.Y) * after.Height / before.Height) / height, -10, 10);
            }
        }

        Raise(nameof(Zoom));
        Raise(nameof(PanXOffset));
        Raise(nameof(PanYOffset));
        renderer.RenderRequest();
    }

    internal void UpdateViewport(Viewport value, int width, int height, double sourceRatio)
    {
        SetUI(ref sourceAspectRatio, sourceRatio, propertyName: nameof(SourceAspectRatio));
        SetUI(ref viewport, value, propertyName: nameof(Viewport));
        Rect region = Rect.Empty;
        if (value.Width > 0 && value.Height > 0 && width > 0 && height > 0)
        {
            var intersection = Rect.Intersect(new Rect(value.X, value.Y, value.Width, value.Height), new Rect(0, 0, width, height));
            if (!intersection.IsEmpty)
                region = new Rect((intersection.X - value.X) / value.Width, (intersection.Y - value.Y) / value.Height,
                    intersection.Width / value.Width, intersection.Height / value.Height);
        }
        SetUI(ref visibleRegion, region, propertyName: nameof(VisibleRegion));
    }

    void Change<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string property = null)
    {
        lock (renderer.OutputSync)
        {
            if (Disposed || EqualityComparer<T>.Default.Equals(field, value))
                return;
            field = value;
        }
        Raise(property);
        renderer.RenderRequest();
    }

    static bool ValidPoint(Point point) => double.IsFinite(point.X) && double.IsFinite(point.Y);
    static double ClampZoom(double value) => double.IsFinite(value) ? Math.Clamp(value, 1, 10000) : 100;

    public void Dispose() => renderer.RemoveOutput(this);
}
