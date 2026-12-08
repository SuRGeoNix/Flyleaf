using System.Windows;
using Vortice.Mathematics;
using WPoint = System.Windows.Point;

namespace FlyleafLib.MediaFramework.MediaRenderer;

/// <summary>Runtime presentation adjustments for this renderer.</summary>
public unsafe partial class Renderer
{
    /// <summary>
    /// Whether to use Dolby Vision reconstruction or the compatible base layer
    /// </summary>
    public bool DoviPreferBaseLayer;

    /// <summary>
    /// Whether to use Dolby L1 metadata or Flyleaf's histogram for tone mapping
    /// </summary>
    public bool DoviUseHDRDetect;

    /// <summary>
    /// Preferred processing backend. Auto selects a suitable processor; VideoProcessor reports
    /// the effective backend after capability fallback or panorama requirements are applied.
    /// </summary>
    public VideoProcessors PreferredVideoProcessor
    {
        get => preferredVideoProcessor;
        set
        {
            if (Set(ref preferredVideoProcessor, value)) VPSwitchCheck();
        }
    }
    VideoProcessors preferredVideoProcessor = VideoProcessors.Auto;

    /// <summary>Position of alpha encoded in a split video frame.</summary>
    public SplitFrameAlphaPosition SplitFrameAlphaPosition
    {
        get => splitFrameAlphaPosition;
        set
        {
            if (Set(ref splitFrameAlphaPosition, value))
                VPRequest(VPRequestType.ReConfigVP);
        }
    }
    SplitFrameAlphaPosition splitFrameAlphaPosition;

    /// <summary>Requested deinterlacing mode (D3D11 processing only); FieldType reports the effective mode.</summary>
    public DeInterlace DeInterlace
    {
        get => deInterlace;
        set
        {
            if (!Set(ref deInterlace, value)) return;
            var request = VPRequestType.Deinterlace;
            if (scfg != null && VPSelection(out _, out _) != VideoProcessor)
                request |= VPRequestType.ReConfigVP;
            VPRequest(request);
        }
    }
    DeInterlace deInterlace = DeInterlace.Auto;

    /// <summary>Runtime controls for 360 panoramic projection.</summary>
    public Pano360Config Pano360 { get; }

    internal int ProjectionTileAt(double x, double y)
    {
        var viewport = Viewport;
        if (viewport.Width <= 0 || viewport.Height <= 0 || x < viewport.X || y < viewport.Y ||
            x >= viewport.X + viewport.Width || y >= viewport.Y + viewport.Height)
            return -1;

        var (u, v) = ProjectionCoordinates((x - viewport.X) / viewport.Width - 0.5,
            (y - viewport.Y) / viewport.Height - 0.5);
        if (u < -0.5 || u >= 0.5 || v < -0.5 || v >= 0.5)
            return -1;

        return (u < 0 ? 0 : 1) + (v < 0 ? 0 : 2);
    }

    (double U, double V) ProjectionCoordinates(double x, double y)
    {
        var matrix = vsData.Matrix;
        return (matrix.M11 * x - matrix.M21 * y, -matrix.M12 * x + matrix.M22 * y);
    }

    internal void DragFisheye(double deltaX, double deltaY, int tile)
    {
        var viewport = Viewport;
        if (viewport.Width <= 0 || viewport.Height <= 0 || activeProjection != Pano360.Projection)
            return;

        var (u, v) = ProjectionCoordinates(deltaX / viewport.Width, deltaY / viewport.Height);
        if (activeProjection is VideoProjection.FisheyePanorama or VideoProjection.DualFisheyePanorama)
            Pano360.Yaw += 360 * u;
        else if (activeProjection is VideoProjection.FisheyeQuad or VideoProjection.FisheyeQuadPanorama)
            Pano360.DragQuad(activeProjection, tile, u * 2, v * 2,
                ProjectionAspectScale(viewport.Width, viewport.Height));
        else if (activeProjection is VideoProjection.FisheyePerspective or VideoProjection.DualFisheye)
        {
            float scale = (float)Pano360.GetView(activeProjection).HorizontalSlope;
            Pano360.DragPerspective(u * scale, -v * scale * ProjectionAspectScale(viewport.Width, viewport.Height),
                activeProjection == VideoProjection.FisheyePerspective);
        }
    }

    public CornerRadius     CornerRadius            { get => cornerRadius; internal set { if (Set(ref cornerRadius, value)) SwapChain.SetClip(); } }
    internal CornerRadius cornerRadius;

    /// <summary>
    /// Video aspect ratio
    /// </summary>
    public AspectRatio      AspectRatio             { get => aspectRatio;          set { if (Set(ref aspectRatio, value)) VPRequest(VPRequestType.AspectRatio); } }
    AspectRatio aspectRatio = AspectRatio.Keep;
    public void ToggleKeepRatio()
    {
        if (AspectRatio == AspectRatio.Keep)
            AspectRatio = AspectRatio.Fill;
        else if (AspectRatio == AspectRatio.Fill)
            AspectRatio = AspectRatio.Keep;
    }

    /// <summary>
    /// Custom aspect ratio (AspectRatio must be set to Custom to have an effect)
    /// </summary>
    public AspectRatio      AspectRatioCustom       { get => aspectRatioCustom;    set { if (Set(ref aspectRatioCustom, value) && AspectRatio == AspectRatio.Custom) { aspectRatio = AspectRatio.Fill; AspectRatio = AspectRatio.Custom; } } }
    AspectRatio aspectRatioCustom = new(16, 9);

    /// <summary>
    /// Cropping rectangle for the output frame (based on frame size)
    /// </summary>
    public CropRect         Crop                    { get => userCrop;                  set { if (!Set(ref userCrop,        value)) return; HasUserCrop = userCrop != CropRect.Empty; VPRequest(VPRequestType.Crop); } }
    internal CropRect userCrop = CropRect.Empty;
    internal bool HasUserCrop = false;

    // TODO: if we clamp to -0.5 / +0.5 for example it will not work properly with zoom point

    /// <summary>
    /// Pan X Offset to change the X location
    /// </summary>
    public double           PanXOffset              { get => panXOffset;            set { if (Set(ref panXOffset,   Math.Clamp(value, -10, 10))) VPRequest(VPRequestType.Viewport); } }
    internal double panXOffset;

    /// <summary>
    /// Pan Y Offset to change the Y location
    /// </summary>
    public double           PanYOffset              { get => panYOffset;            set { if (Set(ref panYOffset,   Math.Clamp(value, -10, 10))) VPRequest(VPRequestType.Viewport); } }
    internal double panYOffset;

    /// <summary>
    /// Rotation angle (for D3D11 VP allowed values are 0, 90, 180, 270 only)
    /// </summary>
    public uint             Rotation                { get => userRotation;              set { if (Set(ref userRotation,     value)) VPRequest(VPRequestType.RotationFlip); } }
    internal uint userRotation;

    public bool             HFlip                   { get => userHFlip;                 set { if (Set(ref userHFlip,        value)) VPRequest(VPRequestType.RotationFlip); } }
    internal bool userHFlip;

    public bool             VFlip                   { get => userVFlip;                 set { if (Set(ref userVFlip,        value)) VPRequest(VPRequestType.RotationFlip); } }
    internal bool userVFlip;

    public double           Zoom                    { get => SnapToInt(zoom * 100); set { if (Set(ref zoom, SnapToInt(value / 100))) VPRequest(VPRequestType.Viewport); } }
    internal double zoom = 1;

    public WPoint
                            ZoomCenter              { get => zoomCenter;            set { if (Set(ref zoomCenter,   value)) VPRequest(VPRequestType.Viewport); } }
    internal WPoint zoomCenter = new(0.5, 0.5);

    /// <summary>Whether zoom is relative to the source's display size in physical pixels.</summary>
    public bool OriginalSize => originalSize;
    bool originalSize;

    /// <summary>Selects original size or fit to window and centers the picture at 100% zoom.</summary>
    public void SetOriginalSize(bool enabled)
    {
        Set(ref originalSize, enabled, propertyName: nameof(OriginalSize));
        Set(ref zoom, 1.0, propertyName: nameof(Zoom));
        Set(ref zoomCenter, new(0.5, 0.5), propertyName: nameof(ZoomCenter));
        Set(ref panXOffset, 0.0, propertyName: nameof(PanXOffset));
        Set(ref panYOffset, 0.0, propertyName: nameof(PanYOffset));
        VPRequest(VPRequestType.Viewport);
    }

    public void ResetViewport()
    {
        Set(ref originalSize, false, propertyName: nameof(OriginalSize));
        SetViewport(0, 0, 0, 100, new(0.5, 0.5), CropRect.Empty, AspectRatio.Keep, false, false);
    }

    public void SetViewport(int panX, int panY, uint rotation, double zoom, WPoint p, CropRect crop, AspectRatio ratio, bool hflip, bool vflip)
    {
        AspectRatio = ratio;
        Zoom        = zoom;
        ZoomCenter  = p;
        PanXOffset  = panX;
        PanYOffset  = panY;
        Crop        = crop;
        Rotation    = rotation;
        HFlip       = hflip;
        VFlip       = vflip;

        VPRequest(VPRequestType.Crop | VPRequestType.RotationFlip);
    }

    public void RotateRight()   => Rotation = (userRotation + 90) % 360;
    public void RotateLeft()    => Rotation = userRotation < 90 ? 360 + userRotation - 90 : userRotation - 90;

    public void ZoomIn()        => Zoom += Config.Video.ZoomOffset;
    public void ZoomOut()       => Zoom = Math.Max(Zoom - Config.Video.ZoomOffset, 0);
    public void ZoomIn (WPoint p) { SetZoomWithCenterPoint(p, zoom + Config.Video.ZoomOffset / 100.0); }
    public void ZoomOut(WPoint p) { double zoom = this.zoom - Config.Video.ZoomOffset / 100.0; if (zoom < 0.001) return; SetZoomWithCenterPoint(p, zoom); }
    public void SetZoomAndCenter(double zoom, WPoint p)
    {
        Zoom        = zoom;
        ZoomCenter  = p;
        VPRequest(VPRequestType.Viewport);
    }
    internal void SetZoomWithCenterPoint(Point p, double zoom)
    {
        /* Notes
         * Zooms in a way that the specified point before zoom will be at the same position after zoom
         * 
         * Zoomed Point (ZP)    // the current point in a -possible- zoomed viewport
         * Zoom (Z)
         * Unzoomed Point (UP)  // the actual pixel of the current point
         * Viewport Point (VP)
         * Center Point (CP)
         *
         * UP = (VP + ZP) / Z =>
         * ZP = (UP * Z) - VP
         * CP = VP / (ZP - 1) (when UP = ZP)
         */

        zoom = SnapToInt(zoom);
        Viewport view = Viewport;

        if (!(p.X >= view.X && p.X < view.X + view.Width && p.Y >= view.Y && p.Y < view.Y + view.Height)) // Point out of view
        {
            Zoom = zoom * 100;
            return;
        }

        Point viewport = new(view.X, view.Y);
        RemoveViewportOffsets(ref viewport);
        RemoveViewportOffsets(ref p);

        // Finds the required center point so that p will have the same pixel after zoom
        Point zoomCenter = new(
            GetCenterPoint(zoom, ((p.X - viewport.X) / (this.zoom / zoom)) - p.X) / (view.Width  / this.zoom),
            GetCenterPoint(zoom, ((p.Y - viewport.Y) / (this.zoom / zoom)) - p.Y) / (view.Height / this.zoom));

        // TBR: bug
        //if (zoomCenter.X > 10 || zoomCenter.X < -10)

        SetZoomAndCenter(zoom * 100, zoomCenter);

        void RemoveViewportOffsets(ref Point p)
        {
            p.X -= (SideXPixels / 2 + (panXOffset * ControlWidth));
            p.Y -= (SideYPixels / 2 + (panYOffset * ControlHeight));
        }
    
        double GetCenterPoint(double zoom, double offset)
            => zoom == 1 ? offset : offset / SnapToInt(zoom - 1); // possible bug when zoom = 1 (noticed in out of bounds zoom out)
    }
}

public enum VideoProjection
{
    None,
    Equirectangular,
    FisheyePerspective,
    FisheyePanorama,
    FisheyeQuad,
    FisheyeQuadPanorama,
    DualFisheye,
    DualFisheyePanorama
}

/// <summary>Equidistant lens calibration. Center and radius are relative to the lens's half of the source frame.</summary>
public readonly record struct FisheyeLens(double CenterX, double CenterY, double Radius, double Fov,
    double Roll = 0, double Yaw = 0, double Pitch = 0);

/// <summary>Per-tile adjustments relative to the quad's base orientation and magnification.</summary>
/// <param name="Yaw">Horizontal angle offset in degrees.</param>
/// <param name="Tilt">Pitch offset in degrees for sphere mode, or radial center offset [-0.5, 0.5] for panorama mode.</param>
/// <param name="Zoom">Magnification relative to the normal tile view.</param>
public readonly record struct FisheyeQuadView(double Yaw, double Tilt, double Zoom);

/// <summary>Runtime controls for spherical video and fisheye playback.</summary>
public partial class Pano360Config : NotifyPropertyChanged
{
    const double degreesToRadians = Math.PI / 180;
    static readonly ViewSettings defaultView = new(0, 0, 0.5, 90);
    readonly Renderer renderer;
    readonly object viewLock = new();
    readonly ViewSettings[] views = new ViewSettings[(int)VideoProjection.DualFisheyePanorama + 1];
    VideoProjection viewMode;

    internal readonly record struct ViewSettings(double Yaw, double Pitch, double Zoom, double Fov)
    {
        internal double HorizontalSlope => Math.Tan(Fov * degreesToRadians / 2) / Zoom;
    }

    internal Pano360Config(Renderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        this.renderer = renderer;
        Array.Fill(views, defaultView);
    }

    // Hosts cancel gestures/inertia when this view is reset or its mode changes.
    internal event Action NavigationReset;

    /// <summary>Enables projection. Turning it on from None selects Equirectangular.</summary>
    public bool Enabled
    {
        get => projection != VideoProjection.None;
        set
        {
            if (value != Enabled)
                Projection = value ? VideoProjection.Equirectangular : VideoProjection.None;
        }
    }

    /// <summary>Selects the projection and restores its own viewing direction and zoom.</summary>
    public VideoProjection Projection
    {
        get => projection;
        set
        {
            if (value is < VideoProjection.None or > VideoProjection.DualFisheyePanorama) return;

            VideoProjection previousMode;
            ViewSettings previousView, nextView;
            lock (viewLock)
            {
                previousMode = projection;
                if (previousMode == value) return;

                previousView = views[(int)viewMode];
                if (value != VideoProjection.None)
                {
                    // Allow callers to set initial view values before enabling projection.
                    if (viewMode == VideoProjection.None)
                        views[(int)value] = previousView;
                    viewMode = value;
                }
                nextView = views[(int)viewMode];
                projection = value;
            }
            NavigationReset?.Invoke();
            Raise(nameof(Projection));
            if ((previousMode == VideoProjection.None) != (value == VideoProjection.None)) Raise(nameof(Enabled));
            NotifyViewChange(previousView, nextView);
            renderer.VPRequest(VPRequestType.ReConfigVP);
        }
    }
    volatile VideoProjection projection;

    ViewSettings CurrentView { get { lock (viewLock) return views[(int)viewMode]; } }

    internal ViewSettings GetView(VideoProjection mode)
    {
        lock (viewLock) return views[(int)mode];
    }

    void UpdateView(double? yaw = null, double? pitch = null, double? zoom = null, double? fov = null)
    {
        ViewSettings before, after;
        lock (viewLock)
        {
            ref var view = ref views[(int)viewMode];
            before = view;
            after = new(yaw ?? before.Yaw, pitch ?? before.Pitch, zoom ?? before.Zoom, fov ?? before.Fov);
            if (before == after) return;
            view = after;
        }
        NotifyViewChange(before, after);
        renderer.VPRequest(VPRequestType.UpdatePano);
    }

    void NotifyViewChange(ViewSettings before, ViewSettings after)
    {
        if (before.Yaw != after.Yaw) Raise(nameof(Yaw));
        if (before.Pitch != after.Pitch) Raise(nameof(Pitch));
        if (before.Zoom != after.Zoom) Raise(nameof(Zoom));
        if (before.Fov != after.Fov) Raise(nameof(Fov));
    }

    internal bool CanDrag => Enabled;
    internal bool CanWheelZoom => Enabled && projection is not (VideoProjection.FisheyePanorama or VideoProjection.DualFisheyePanorama);

    internal void DragPerspective(double x, double y, bool limitToLens)
    {
        // Apply the same pitch and yaw rotations as the shader to the drag ray.
        var view = CurrentView;
        var (sinPitch, cosPitch) = Math.SinCos(view.Pitch * degreesToRadians);
        var (sinYaw, cosYaw) = Math.SinCos(view.Yaw * degreesToRadians);
        double z = cosPitch - sinPitch * y;
        y = cosPitch * y + sinPitch;
        (x, z) = (cosYaw * x + sinYaw * z, cosYaw * z - sinYaw * x);

        // Keep the center of the navigated view within the lens coverage.
        if (limitToLens)
        {
            double radial = Math.Sqrt(x * x + y * y);
            double limit = FisheyeFov * degreesToRadians / 2;
            if (radial > 0 && Math.Atan2(radial, z) > limit)
            {
                var (sinLimit, cosLimit) = Math.SinCos(limit);
                double scale = sinLimit / radial;
                x *= scale;
                y *= scale;
                z = cosLimit;
            }
        }

        double nextYaw = NormalizeYaw(Math.Atan2(x, z) / degreesToRadians);
        double nextPitch = Math.Clamp(Math.Atan2(y, Math.Sqrt(x * x + z * z)) / degreesToRadians, -88.2, 88.2);
        UpdateView(yaw: nextYaw, pitch: nextPitch);
    }

    internal void WheelZoom(int delta, int tile)
    {
        if (projection == VideoProjection.Equirectangular)
            Fov += delta > 0 ? -5 : 5;
        else if (projection is VideoProjection.FisheyeQuad or VideoProjection.FisheyeQuadPanorama)
        {
            var view = GetQuadView(projection, tile);
            SetQuadView(projection, tile, view with { Zoom = view.Zoom * Math.Pow(1.1, delta / 120.0) });
        }
        else
        {
            double magnification = Math.Pow(1.1, delta / 120.0);
            Fov = 2 * Math.Atan(Math.Tan(Fov * degreesToRadians / 2) / magnification) / degreesToRadians;
        }
    }

    /// <summary>Fisheye lens field of view across the circle in degrees [1, 359], for perspective and quad views.</summary>
    public double FisheyeFov
    {
        get => fisheyeFov;
        set
        {
            if (double.IsFinite(value) && Set(ref fisheyeFov, Math.Clamp(value, 1, 359)))
                renderer.VPRequest(VPRequestType.UpdatePano);
        }
    }
    double fisheyeFov = 180;

    /// <summary>Horizontal lens center in the visible frame [0, 1].</summary>
    public double FisheyeCenterX
    {
        get => fisheyeCenterX;
        set
        {
            if (double.IsFinite(value) && Set(ref fisheyeCenterX, Math.Clamp(value, 0, 1)))
                renderer.VPRequest(VPRequestType.UpdatePano);
        }
    }
    double fisheyeCenterX = 0.5;

    /// <summary>Vertical lens center in the visible frame [0, 1].</summary>
    public double FisheyeCenterY
    {
        get => fisheyeCenterY;
        set
        {
            if (double.IsFinite(value) && Set(ref fisheyeCenterY, Math.Clamp(value, 0, 1)))
                renderer.VPRequest(VPRequestType.UpdatePano);
        }
    }
    double fisheyeCenterY = 0.5;

    /// <summary>Lens radius as a fraction of half the shorter visible frame dimension [0.01, 2].</summary>
    public double FisheyeRadius
    {
        get => fisheyeRadius;
        set
        {
            if (double.IsFinite(value) && Set(ref fisheyeRadius, Math.Clamp(value, 0.01, 2)))
                renderer.VPRequest(VPRequestType.UpdatePano);
        }
    }
    double fisheyeRadius = 1;

    /// <summary>Horizontal viewing angle in degrees, wrapped to [-180, 180).</summary>
    public double Yaw
    {
        get => CurrentView.Yaw;
        set
        {
            if (double.IsFinite(value)) UpdateView(yaw: NormalizeYaw(value));
        }
    }
    static double NormalizeYaw(double value) => ((value % 360) + 540) % 360 - 180;

    /// <summary>Vertical viewing angle in degrees [-88.2, 88.2]; positive looks down.</summary>
    public double Pitch
    {
        get => CurrentView.Pitch;
        set
        {
            if (double.IsFinite(value)) UpdateView(pitch: Math.Clamp(value, -88.2, 88.2));
        }
    }

    /// <summary>Projection zoom [0.1, 2.0], default 0.5. Separate from renderer framing zoom.</summary>
    public double Zoom
    {
        get => CurrentView.Zoom;
        set
        {
            if (double.IsFinite(value)) UpdateView(zoom: Math.Clamp(value, 0.1, 2.0));
        }
    }

    /// <summary>Horizontal field of view [30, 150] degrees, before projection Zoom is applied.</summary>
    public double Fov
    {
        get => CurrentView.Fov;
        set
        {
            if (double.IsFinite(value)) UpdateView(fov: Math.Clamp(value, 30.0, 150.0));
        }
    }

    /// <summary>Resets the current view and its tiles to their default orientation and magnification.</summary>
    public void Reset()
    {
        NavigationReset?.Invoke();
        ViewSettings before;
        lock (viewLock)
        {
            ref var view = ref views[(int)viewMode];
            before = view;
            view = defaultView;
            ResetQuadViews(viewMode);
        }
        NotifyViewChange(before, defaultView);
        renderer.VPRequest(VPRequestType.UpdatePano);
    }
}
