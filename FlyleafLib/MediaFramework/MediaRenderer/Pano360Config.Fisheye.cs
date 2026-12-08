namespace FlyleafLib.MediaFramework.MediaRenderer;

public partial class Pano360Config
{
    static readonly FisheyeQuadView defaultQuadView = new(0, 0, 1);
    readonly object fisheyeLock = new();
    readonly FisheyeQuadView[] sphereViews = [defaultQuadView, defaultQuadView, defaultQuadView, defaultQuadView];
    readonly FisheyeQuadView[] panoramaViews = [defaultQuadView, defaultQuadView, defaultQuadView, defaultQuadView];
    FisheyeLens leftLens = new(0.5, 0.5, 1, 195);
    FisheyeLens rightLens = new(0.5, 0.5, 1, 195);

    /// <summary>Calibration for the lens stored in the left half of a dual-fisheye frame.</summary>
    public FisheyeLens LeftLens
    {
        get { lock (fisheyeLock) return leftLens; }
        set => SetLens(ref leftLens, value, nameof(LeftLens));
    }

    /// <summary>Calibration for the lens stored in the right half of a dual-fisheye frame, facing forward at zero yaw.</summary>
    public FisheyeLens RightLens
    {
        get { lock (fisheyeLock) return rightLens; }
        set => SetLens(ref rightLens, value, nameof(RightLens));
    }

    void SetLens(ref FisheyeLens lens, FisheyeLens value, string name)
    {
        if (!double.IsFinite(value.CenterX) || !double.IsFinite(value.CenterY) || !double.IsFinite(value.Radius) ||
            !double.IsFinite(value.Fov) || !double.IsFinite(value.Roll) || !double.IsFinite(value.Yaw) || !double.IsFinite(value.Pitch))
            return;

        value = new(Math.Clamp(value.CenterX, 0, 1), Math.Clamp(value.CenterY, 0, 1),
            Math.Clamp(value.Radius, 0.01, 2), Math.Clamp(value.Fov, 1, 359), NormalizeYaw(value.Roll),
            NormalizeYaw(value.Yaw), Math.Clamp(value.Pitch, -90, 90));
        lock (fisheyeLock)
        {
            if (lens == value) return;
            lens = value;
        }
        Raise(name);
        renderer.VPRequest(VPRequestType.UpdatePano);
    }

    FisheyeQuadView[] QuadViews(VideoProjection mode) => mode switch
    {
        VideoProjection.FisheyeQuad => sphereViews,
        VideoProjection.FisheyeQuadPanorama => panoramaViews,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    /// <summary>Gets the adjustments for one tile in either quad mode. Tiles are indexed from 0, in row order.</summary>
    public FisheyeQuadView GetQuadView(VideoProjection mode, int tile)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)tile, 3u, nameof(tile));
        lock (fisheyeLock) return QuadViews(mode)[tile];
    }

    /// <summary>Changes one tile in either quad mode. Tiles are indexed from 0, in row order.</summary>
    public void SetQuadView(VideoProjection mode, int tile, FisheyeQuadView view)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)tile, 3u, nameof(tile));
        var views = QuadViews(mode);
        if (!double.IsFinite(view.Yaw) || !double.IsFinite(view.Tilt) || !double.IsFinite(view.Zoom)) return;

        bool panorama = mode == VideoProjection.FisheyeQuadPanorama;
        double limit = panorama ? 0.5 : 180;
        view = new(NormalizeYaw(view.Yaw), Math.Clamp(view.Tilt, -limit, limit), Math.Clamp(view.Zoom, panorama ? 1 : 0.25, 8));
        lock (fisheyeLock)
        {
            if (views[tile] == view) return;
            views[tile] = view;
        }
        if (Projection == mode) renderer.VPRequest(VPRequestType.UpdatePano);
    }

    void ResetQuadViews(VideoProjection mode)
    {
        if (mode is VideoProjection.FisheyeQuad or VideoProjection.FisheyeQuadPanorama)
            lock (fisheyeLock) Array.Fill(QuadViews(mode), defaultQuadView);
    }

    internal double QuadPitch(double pitch, FisheyeQuadView view)
        => Math.Clamp(pitch + view.Tilt - 45, -FisheyeFov / 2, -0.1);

    internal static double PanoramaCenter(FisheyeQuadView view)
    {
        double halfDepth = 0.5 / view.Zoom;
        return Math.Clamp(0.5 + view.Tilt, halfDepth, 1 - halfDepth);
    }

    internal void DragQuad(VideoProjection mode, int tile, double u, double v, double aspectScale)
    {
        var view = GetQuadView(mode, tile);
        if (mode == VideoProjection.FisheyeQuadPanorama)
        {
            double halfDepth = 0.5 / view.Zoom;
            double center = Math.Clamp(PanoramaCenter(view) + v / view.Zoom, halfDepth, 1 - halfDepth);
            SetQuadView(mode, tile, view with { Yaw = view.Yaw + 90 * u / view.Zoom, Tilt = center - 0.5 });
            return;
        }

        var group = GetView(mode);
        double slope = group.HorizontalSlope / view.Zoom;
        double x = u * slope, y = -v * slope * aspectScale;
        var (sinTilt, cosTilt) = Math.SinCos(QuadPitch(group.Pitch, view) * degreesToRadians);
        double z = cosTilt - sinTilt * y;
        y = cosTilt * y + sinTilt;
        double radial = Math.Sqrt(x * x + y * y);
        double pitch = Math.Clamp(-Math.Atan2(radial, z) / degreesToRadians, -FisheyeFov / 2, -0.1);
        double yaw = view.Yaw - Math.Atan2(x, -y) / degreesToRadians;
        SetQuadView(mode, tile, view with { Yaw = yaw, Tilt = pitch - group.Pitch + 45 });
    }
}
