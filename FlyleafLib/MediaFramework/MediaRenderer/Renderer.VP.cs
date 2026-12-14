using System.Linq;

using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Point = System.Windows.Point;

using FlyleafLib.MediaFramework.MediaFrame;
using FlyleafLib.MediaFramework.MediaStream;

using static FlyleafLib.Utils.NativeMethods;

namespace FlyleafLib.MediaFramework.MediaRenderer;

public unsafe partial class Renderer
{
    public event EventHandler ViewportChanged;

    /// <summary>Raised on the UI dispatcher after filter setup or processor reconfiguration.</summary>
    public event EventHandler FiltersChanged;

    public DisplayLuminanceSnapshot? GetDisplayLuminance()
    {
        lock (lockDevice)
        {
            if (D3Disposed || scfg == null) return null;
            return new(
                DisplayLuminanceRange.Resolve(-1, -1, autoSDRMinNits, autoSDRPeakNits, false),
                DisplayLuminanceRange.Resolve(ucfg.TargetSDRMinNits, ucfg.TargetSDRPeakNits, autoSDRMinNits, autoSDRPeakNits, false),
                DisplayLuminanceRange.Resolve(-1, -1, autoHDRMinNits, autoHDRPeakNits, true),
                DisplayLuminanceRange.Resolve(ucfg.TargetHDRMinNits, ucfg.TargetHDRPeakNits, autoHDRMinNits, autoHDRPeakNits, true),
                hdrSwapchain, VideoProcessor != VideoProcessors.D3D11 && UsesDisplayMapping,
                new(hdrData.TargetMinNits, hdrData.TargetPeakNits));
        }
    }

    /// <summary>Available source pixels for user cropping, after source/padding crop and before split-alpha layout.</summary>
    public (uint Width, uint Height) GetCropBounds()
    {
        lock (lockDevice)
        {
            if (D3Disposed || scfg == null) return (0, 0);
            var sourceWidth = VideoProcessor == VideoProcessors.SwsScale ? swsWidth : scfg.txtWidth;
            var sourceHeight = VideoProcessor == VideoProcessors.SwsScale ? swsHeight : scfg.txtHeight;
            var sourceCrop = VideoProcessor == VideoProcessors.SwsScale ? swsCrop : scfg.Crop;
            return ((uint)Math.Max(0, (long)sourceWidth - sourceCrop.Left - sourceCrop.Right),
                (uint)Math.Max(0, (long)sourceHeight - sourceCrop.Top - sourceCrop.Bottom));
        }
    }

    /// <summary>Captures the active processor and references to its existing configuration filters.</summary>
    public (VideoProcessors Processor, FLFilter[] FlyleafFilters, D3Filter[] D3D11Filters) GetVideoFilters()
    {
        lock (lockDevice)
        {
            if (D3Disposed || scfg == null) return (VideoProcessors.Auto, [], []);
            return (VideoProcessor, ucfg.FLFilters.Values.ToArray(), ucfg.D3Filters.Values.Where(f => f.Available).ToArray());
        }
    }

    void NotifyFiltersChanged()
    {
        if (FiltersChanged != null) UI(() => FiltersChanged?.Invoke(this, EventArgs.Empty));
    }

    public VideoProcessors  VideoProcessor  { get; private set; } = VideoProcessors.Auto; // Ensures we catch the 'change' initially
    public Viewport         Viewport        { get; private set; }
    public int              ControlWidth    { get; private set; }
    public int              ControlHeight   { get; private set; }
    public uint             VisibleWidth    { get; private set; }
    public uint             VisibleHeight   { get; private set; }
    public AspectRatio      DAR             { get; private set; }

    /// <summary>Returns the video viewport normalized to its render surface, or an empty rectangle if the stream has no viewport yet.</summary>
    public System.Windows.Rect GetVideoViewport(VideoStream stream)
    {
        var snapshot = Volatile.Read(ref videoViewport);
        return !Disposed && snapshot != null && ReferenceEquals(snapshot.Stream, stream)
            ? snapshot.Bounds : System.Windows.Rect.Empty;
    }
    sealed record VideoViewportSnapshot(VideoStream Stream, System.Windows.Rect Bounds);
    VideoViewportSnapshot videoViewport;

    VideoStream     scfg;

    CropRect        crop;
    uint            rotation;

    public int      SideXPixels     => sideXPixels;
    public int      SideYPixels     => sideYPixels;
    int             sideXPixels, sideYPixels;
    internal double curRatio, keepRatio, fillRatio;
    double PanoramaAspectRatio => VideoProcessor == VideoProcessors.D3D11 ? 0 : activeProjection switch
    {
        VideoProjection.FisheyePanorama => 4, // 360 degrees around the lens, 90 from rim to center.
        VideoProjection.DualFisheyePanorama => 2, // 360 degrees of longitude, 180 of latitude.
        _ => 0
    };
    double PictureAspectRatio
    {
        get
        {
            double panoramaRatio = PanoramaAspectRatio;
            return panoramaRatio > 0 ? panoramaRatio : keepRatio;
        }
    }

    bool            canFL;
    int             pendingVPRequests;
    VPRequestType   vpRequests; // Render-thread work, including requests added by the current pass

    float           autoSDRMinNits      = 0.203f;
    float           autoSDRPeakNits     = 203;
    float           autoHDRMinNits      = 0.0f;
    float           autoHDRPeakNits     = 1000.0f;
    bool            displayHDREnabled;
    bool            hdrSwapchain;

    internal delegate VideoFrame FillPlanesDelegate(ref AVFrame* frame);
    internal FillPlanesDelegate FillPlanes;

    internal void VPRequest(VPRequestType request, bool execute = true)
    {
        request = FilterVPRequests(request);
        if (request == VPRequestType.Empty)
            return;

        Interlocked.Or(ref pendingVPRequests, (int)request);
        if (execute)
            RenderRequest();
    }

    VPRequestType TakeVPRequests()
        => FilterVPRequests((VPRequestType)Interlocked.Exchange(ref pendingVPRequests, 0));

    VPRequestType FilterVPRequests(VPRequestType requests)
    {
        var stream = scfg;
        return stream != null && ReferenceEquals(stream, VideoDecoder.VideoStream)
            ? requests
            : requests & ~(VPRequestType.RotationFlip | VPRequestType.Crop | VPRequestType.Deinterlace |
                          VPRequestType.ReConfigVP | VPRequestType.UpdateNvidiaSuperResolution);
    }

    VideoProcessors VPSelection(out bool supportsFlyleaf, out D3InputConfig d3Input)
    {
        /* D3 Pros
         * - Performance & Power Efficiency
         * - Deinterlace & Super Resolution     ** Might Switch VP
         * - Scaling (?) & Extra/More Accurate Filters (?)
         * 
         * D3 Cons
         * - Extra rendering steps for SW Frames
         * 
         * FL Pros
         * - Alpha Channel & Split Frame Alpha  ** Might Switch VP
         * - HV Flip                            ** Might Switch VP
         * - HDR to SDR
         * 
         * Sws Pros
         * - More Pixel Formats (e.g. Paletted, BE, higher bit depth?)
         * - More Scaling Algorithms (but we don't use them currently as FillPlanes is at pre-Scale stage *only for Bitmap subs)
         * 
         * Sws Cons
         * - Slow Performance (CPU/RAM)
         */

        d3Input = default;
        supportsFlyleaf = VideoDecoder.HWAccelerated ||
            (!scfg.MixedPlaneStrides && !scfg.PixelFormatDesc->flags.HasFlag(PixFmtFlags.Pal) &&
             FLSWUploadFormat(out _) != AVPixelFormat.None);

        // Projection is performed by the Flyleaf pixel shader.
        if (Pano360.Enabled)
            return supportsFlyleaf ? VideoProcessors.Flyleaf : VideoProcessors.SwsScale;

        var preferred = PreferredVideoProcessor;
        if (preferred == VideoProcessors.Flyleaf && supportsFlyleaf)
            return VideoProcessors.Flyleaf;

        if (preferred == VideoProcessors.SwsScale) // always support?
            return VideoProcessors.SwsScale;

        var fieldType = DeInterlace == DeInterlace.Auto ? scfg.FieldOrder : (VideoFrameFormat)DeInterlace;
        bool requiresFL =
            // Alpha | Split Frame Alpha | HV Flip | BT.2020/HDR
            FLDoviSupported() || scfg.ColorSpace == ColorSpace.BT2020 || scfg.iccData != null || userHFlip || userVFlip || SplitFrameAlphaPosition != SplitFrameAlphaPosition.None || scfg.PixelFormatDesc->flags.HasFlag(PixFmtFlags.Alpha) ||
            // SW w/o Deinterlace | Super Resolution
            (!VideoDecoder.HWAccelerated && fieldType == VideoFrameFormat.Progressive && !IsSuperResolutionRequestedForInput());

        // Auto can select Flyleaf before probing any D3D11 resources.
        if (preferred != VideoProcessors.D3D11 && supportsFlyleaf && requiresFL)
            return VideoProcessors.Flyleaf;

        if (VideoDecoder.HWAccelerated || (!scfg.VFlip && !scfg.MixedPlaneStrides && scfg.PixelComp0Depth == 8))
            lock (lockD3)
                if (!D3Disposed && vp != null && D3SelectInput(fieldType) is { } input)
                {
                    d3Input = input;
                    return VideoProcessors.D3D11;
                }

        return supportsFlyleaf ? VideoProcessors.Flyleaf : VideoProcessors.SwsScale;
    }

    internal bool VPConfig(VideoStream videoStream, AVFrame* frame)
    {
        lock (lockRenderLoops)
            Frames.SetRendererFrame(null);
        
        scfg = videoStream;
        Interlocked.And(ref pendingVPRequests, ~(int)VPRequestType.ReConfigVP);
        VPConfigHelper(true, frame);

        return true; // todo
    }
    internal void VPSwitchCheck(VPRequestType request = VPRequestType.Empty)
    {
        if (scfg != null && ReferenceEquals(scfg, VideoDecoder.VideoStream) && VideoProcessor != VPSelection(out _, out _))
            request |= VPRequestType.ReConfigVP;

        VPRequest(request);
    }
    void VPSwitch()
    {   // Called from ProcessRequests (RenderLoop) | lockRenderLoops
        bool wasRunning = VideoDecoder.IsRunning;
        if (wasRunning)
        {
            Monitor.Exit(lockRenderLoops);
            VideoDecoder.Pause();
            Monitor.Enter(lockRenderLoops);
        }

        try
        {
            lock (Frames)
            {
                var oldvp = VideoProcessor;
                var avframe = Frames.RendererFrame?.AVFrame;
                if (avframe == null)
                    avframe = Frames.Last?.AVFrame;

                VPConfigHelper(request: false, avframe); // this comes from RenderLoop

                if (oldvp == VideoProcessor)
                    return;

                if (!VideoDecoder.HWAccelerated)
                {
                    Frames.Dispose();

                    if (SwapChain.CanPresent)
                    {
                        context.OMSetRenderTargets(SwapChain.BackBufferRtv);
                        context.ClearRenderTargetView(SwapChain.BackBufferRtv, ucfg.flBackColor);
                        SwapChain.Present(1, PresentFlags.None);
                    }

                    return;
                }

                bool renderFrameDone = false;
                var curFrame = Frames.First;
                while (curFrame != null)
                {
                    if (Frames.RendererFrame == curFrame)
                        renderFrameDone = true;

                    VPSwitchFrame(curFrame);
                    curFrame = curFrame.Next;
                }

                if (!renderFrameDone && Frames.RendererFrame != null)
                    VPSwitchFrame(Frames.RendererFrame);
            }
        }
        finally
        {
            if (wasRunning)
            {
                Monitor.Exit(lockRenderLoops);
                VideoDecoder.Start();
                Monitor.Enter(lockRenderLoops);
            }
        }
    }
    void VPSwitchFrame(VideoFrame mFrame)
    {   // TBR: Cannot run in parallel with Fill Frames!!! (same txt/srv/swsframe etc..)
        mFrame.DisposeTexture();

        if (mFrame.AVFrame != null) // HW Frame
        {
            if (VideoProcessor == VideoProcessors.D3D11)
                D3BindHardwareInput(mFrame);
            else if (VideoProcessor == VideoProcessors.Flyleaf)
            {
                srvDesc[0].Texture2DArray.FirstArraySlice = srvDesc[1].Texture2DArray.FirstArraySlice = (uint)mFrame.AVFrame->data[1];
                mFrame.SRV = [
                    device.CreateShaderResourceView(ffTexture, srvDesc[0]),
                    device.CreateShaderResourceView(ffTexture, srvDesc[1])];
            }
            else if (VideoProcessor == VideoProcessors.SwsScale)
            {
                var frame   = av_frame_alloc();
                int ret     = av_hwframe_transfer_data(frame, mFrame.AVFrame, 0);
                ret         = av_frame_copy_props(frame, mFrame.AVFrame);
                SwsFillPlanesHelper(mFrame, frame);
                av_frame_free(&frame);
            }
        }
    }
    void VPConfigHelper(bool request, AVFrame* frame)
    {
        if (scfg == null)
            return;

        // Restore the default after a format that only permits shader reads.
        txtDesc[0].BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget;
        var oldVP       = VideoProcessor;
        var vpRequests  = VPRequestType.RotationFlip | VPRequestType.Crop | VPRequestType.UpdatePS | VPRequestType.UpdateSwapChain; // TBR: we should set them all here as we don't compare with previous states
        var processor = VPSelection(out canFL, out var d3Input);
        if (processor == VideoProcessors.D3D11 && d3Input.PackPlanes && !D3EnsurePackPipeline())
            processor = VPSelection(out canFL, out d3Input);
        VideoProcessor  = processor;
        isPQSpline      = false;
        isDovi          = false;
        DynamicRange    = "SDR";
        
        if (CanTrace) Log.Trace($"Preparing planes for {scfg.PixelFormatStr} with {VideoProcessor}");

        if (VideoProcessor == VideoProcessors.D3D11)
        {
            if (VideoProcessor != oldVP)
            {
                RaiseUI(nameof(VideoProcessor));
                vpRequests |= VPRequestType.Resize;
                RefreshD3Filters();
            }

            D3Config(frame, d3Input);
        }
        else
        {
            if (VideoProcessor != oldVP)
            {
                RaiseUI(nameof(VideoProcessor));

                if (oldVP == VideoProcessors.D3D11)
                {
                    DisableSuperRes();
                    SwapChain.VPOV?.Dispose();
                    context.VSSetShader(vsMain);
                    psIdPrev = null;

                    if (FieldType != VideoFrameFormat.Progressive)
                    {
                        FieldType = VideoFrameFormat.Progressive;
                        RaiseUI(nameof(FieldType));
                    }
                }

                RefreshFLFilters();
            }

            FLSwsConfig(frame);
            FLConfigureChromaSiting(psCase, ref psData);
        }

        if (flUploadBuffer != null && FillPlanes != FLSWFillPlanesConverted)
            flUploadBuffer = null;

        if (player != null)
        {
            RaiseUI(nameof(DynamicRange));

            VPRequest(vpRequests, execute: request);
        }
        else // TBR: Extractor
        {
            VPRequest(vpRequests & ~VPRequestType.Resize, execute: false);
            Interlocked.And(ref pendingVPRequests, ~(int)VPRequestType.Resize); // No SwapChain

            if (VideoProcessor == VideoProcessors.D3D11)
                D3ProcessRequests();
            else
                FLProcessRequests();
        }

        NotifyFiltersChanged();
        if (CanDebug) Log.Debug($"Prepared planes for {scfg.PixelFormatStr} with {VideoProcessor} [{psCase}]");
    }

    internal void UpdateDisplay()
    {
        var output = GetCurrentOutput();
        if (output == null)
            return;

        bool    updated         = false;
        bool    hdrStateUpdated = false;
        float   sdrMinNits      = 0.203f;
        float   sdrPeakNits     = 203.0f;
        float   hdrMinNits      = 0.0f;
        float   hdrPeakNits     = 1000.0f;
        bool    hdrEnabled      = false;

        try
        {
            var desc = output.Description;

            DisplayConfig.TryGetHDRInfo(desc.DeviceName, out var hdr);
            hdrEnabled = hdr.Enabled;

            IDXGIOutput6 output6;
            try { output6 = output.QueryInterfaceOrNull<IDXGIOutput6>(); } finally { }

            if (output6 != null)
            {
                var desc1 = output6.Description1;

                sdrMinNits = desc1.MinLuminance;
                if (!hdr.Supported)
                    sdrPeakNits = desc1.MaxLuminance;

                if (hdr.Supported)
                {
                    hdrMinNits = MathF.Max(desc1.MinLuminance, 0.0f);
                    if (desc1.MaxLuminance > 0)
                        hdrPeakNits = desc1.MaxLuminance;
                }

                var coord = desc1.DesktopCoordinates;
                if (ucfg.MaxVerticalResolutionAuto != coord.Bottom - coord.Top)
                {
                    updated = true;
                    ucfg.MaxVerticalResolutionAuto = coord.Bottom - coord.Top;
                }

                output6.Dispose();
            }

            // When Windows HDR is enabled, this is the white level used for SDR
            // content on the HDR desktop. It remains our SDR-swapchain target.
            if (hdr.Enabled && hdr.SDRWhiteNits is float sdrWhite)
                sdrPeakNits = sdrWhite;
        }
        catch { }
        finally
        {
            output.Dispose();
        }

        if (autoSDRMinNits != sdrMinNits)
        {
            autoSDRMinNits = sdrMinNits;
            updated = true;
        }

        if (autoSDRPeakNits != sdrPeakNits)
        {
            autoSDRPeakNits = sdrPeakNits;
            RaiseUI(nameof(SubtitleWhiteNits));
            updated = true;
        }

        if (autoHDRMinNits != hdrMinNits)
        {
            autoHDRMinNits = hdrMinNits;
            updated = true;
        }

        if (autoHDRPeakNits != hdrPeakNits)
        {
            autoHDRPeakNits = hdrPeakNits;
            updated = true;
        }

        if (displayHDREnabled != hdrEnabled)
        {
            displayHDREnabled = hdrEnabled;
            hdrStateUpdated = true;
        }

        if (hdrStateUpdated)
            VPRequest(VPRequestType.UpdateSwapChain, execute: false);

        if (updated)
            FLUpdateTargetNits();

        if (updated || hdrStateUpdated)
            RenderRequest();
    }

    void UpdateHDRSwapchain()
    {
        bool enabled = CanHDRDisplay;
        
        if (SwapChain.Disposed)
            enabled = false;
        else
        {
            if (SwapChain.HDR != enabled)
                SwapChain.SetHDR(enabled);

            enabled = SwapChain.HDR;
        }

        if (hdrSwapchain != enabled)
        {
            hdrSwapchain = enabled;
            FLUpdateTargetNits();

            if (VideoProcessor == VideoProcessors.D3D11)
                vpRequests |= VPRequestType.Resize;
        }
    }

    IDXGIOutput GetCurrentOutput()
    {
        nint monitor = MonitorFromWindow(SwapChain.DisplayHwnd, MonitorOptions.MONITOR_DEFAULTTONEAREST);
        var current = FindMonitorOutput(DXGIAdapter, monitor);
        if (current != null || monitor == 0 || SwapChain.ControlHwnd != 0 || SwapChain.DisplayHwnd == 0)
            return current;

        // A WinUI window can be on a display driven by a different adapter than the renderer.
        if (DXGI.CreateDXGIFactory1(out IDXGIFactory1 factory).Failure)
            return null;

        using (factory)
        {
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                    if (FindMonitorOutput(adapter, monitor) is { } output)
                        return output;
            }
        }

        return null;

        static IDXGIOutput FindMonitorOutput(IDXGIAdapter adapter, nint monitor)
        {
            for (uint i = 0; adapter.EnumOutputs(i, out var output).Success; i++)
            {
                if (output.Description.Monitor == monitor)
                    return output;

                output.Dispose();
            }
            return null;
        }
    }
    internal void UpdateSize(int width, int height)
    {
        ControlWidth    = width;
        ControlHeight   = height;
    }
    void SetSize()
    {
        if (!SwapChain.CanPresent)
            return;

        SwapChain.SetSize();

        fillRatio = ControlWidth / (double)ControlHeight;
        if (AspectRatio == AspectRatio.Fill)
            curRatio = fillRatio;

        vpRequests |=  VPRequestType.Viewport;
    }
    void SetViewport(int width, int height)
    {
        var stream = scfg;
        bool shouldFill = !OriginalSize && player?.Host?.Player_HandlesRatioResize(width, height) == true;
        Viewport = CalculateViewport(width, height, curRatio, fillRatio, zoom, zoomCenter,
            panXOffset, panYOffset, OriginalSize, shouldFill, out sideXPixels, out sideYPixels);
        var viewport = Viewport;
        Volatile.Write(ref videoViewport, stream != null && width > 0 && height > 0 && viewport.Width > 0 && viewport.Height > 0
            ? new VideoViewportSnapshot(stream, new(viewport.X / (double)width, viewport.Y / (double)height,
                viewport.Width / (double)width, viewport.Height / (double)height))
            : null);
        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    Viewport CalculateViewport(int width, int height, double ratio, double surfaceRatio, double zoom, Point center,
        double panX, double panY, bool originalSize, bool shouldFill, out int sideX, out int sideY)
    {
        sideX = sideY = 0;
        if (width <= 0 || height <= 0 || !double.IsFinite(ratio) || ratio <= 0)
            return default;

        int newWidth, newHeight;
        if (originalSize && VisibleHeight > 0 && keepRatio > 0)
        {
            // Correct non-square source pixels using the display ratio before rotation.
            // Both the swap-chain surface and the resulting viewport use physical pixels.
            int sourceHeight = (int)VisibleHeight;
            int sourceWidth = Math.Max(1, (int)Math.Round(sourceHeight * keepRatio));
            double panoramaRatio = PanoramaAspectRatio;
            if (panoramaRatio > 0)
                sourceHeight = Math.Max(1, (int)Math.Round(sourceWidth / panoramaRatio));
            if (rotation is 90 or 270)
                (sourceWidth, sourceHeight) = (sourceHeight, sourceWidth);

            sideX       = width - sourceWidth;
            sideY       = height - sourceHeight;
            newWidth    = (int)(sourceWidth * zoom);
            newHeight   = (int)(sourceHeight * zoom);
        }
        else
        {
            // A subpixel fit at the surface edge can become a full uncovered pixel
            // when the fitted viewport is truncated to integer dimensions.
            if (ratio < surfaceRatio)
            {
                double unusedWidth = width - height * ratio;
                newHeight   = (int)(height * zoom);
                newWidth    = shouldFill || unusedWidth < 1 ? (int)(width * zoom) : (int)(newHeight * ratio);
                sideX       = (int)unusedWidth & ~1;
            }
            else
            {
                double unusedHeight = height - width / ratio;
                newWidth    = (int)(width * zoom);
                newHeight   = shouldFill || unusedHeight < 1 ? (int)(height * zoom) : (int)(newWidth / ratio);
                sideY       = (int)unusedHeight & ~1;
            }
        }

        int x = (int)(width * panX) + sideX / 2;
        int y = (int)(height * panY) + sideY / 2;
        int xZoomPixels = newWidth - (width - sideX);
        int yZoomPixels = newHeight - (height - sideY);
        return new Viewport((int)(x - xZoomPixels * (float)center.X), (int)(y - yZoomPixels * (float)center.Y), newWidth, newHeight);
    }
    void SetRotation()
    {
        bool was0_180   = rotation == 0 || rotation == 180;
        rotation        = (userRotation + scfg.Rotation) % 360;
        bool is0_180    = rotation == 0 || rotation == 180;

        if (was0_180 != is0_180 && !vpRequests.HasFlag(VPRequestType.Crop)) // TBR: Crop / AspectRatio will check too
        {
            curRatio = 1 / curRatio;
            if (AspectRatio == AspectRatio.Keep)
                player?.Host?.Player_RatioChanged(curRatio);
        }
        
        vpRequests |=  VPRequestType.Viewport;
    }
    void SetAspectRatio()
    {
        bool isKeep = AspectRatio == AspectRatio.Keep;
        if (isKeep)
            curRatio = PictureAspectRatio;
        else if (AspectRatio == AspectRatio.Fill)
            curRatio = fillRatio;
        else
            curRatio = AspectRatio == AspectRatio.Custom ? AspectRatioCustom.Value : AspectRatio.Value;

        if (rotation == 90 || rotation == 270)
            curRatio = 1 / curRatio;

        if (isKeep)
            player?.Host?.Player_RatioChanged(curRatio); // return handled and avoid SetViewport?*

        vpRequests |=  VPRequestType.Viewport;
    }
    void SetBackColor()
    {
        vc?.VideoProcessorSetOutputBackgroundColor(vp, false, ucfg.d3BackColor);
        vpRequests |=  VPRequestType.Viewport;
    }

    void SetVisibleSizeAndRatioHelper()
    {
        int x, y;
        _ = av_reduce(&x, &y, VisibleWidth * scfg.SAR.Num, VisibleHeight * scfg.SAR.Den, 1024 * 1024);
        DAR = new(x, y);
        keepRatio = DAR.Value;

        player?.Video.SetUISize((int)VisibleWidth, (int)VisibleHeight, DAR);

        if (AspectRatio == AspectRatio.Keep)
        {
            double ratio = PictureAspectRatio;
            curRatio = rotation == 0 || rotation == 180 ? ratio : 1 / ratio;
            player?.Host?.Player_RatioChanged(curRatio);
        }
    }

}

[Flags]
enum VPRequestType
{
    Empty           = 0,

    BackColor       = 1 << 0,
    ReConfigVP      = 1 << 1,   // User VP Switch + FL PS Update (e.g. w/o Filters)

    RotationFlip    = 1 << 2,   // Both - Flyleaf (for Flip)
    Resize          = 1 << 3,
    Crop            = 1 << 4,
    AspectRatio     = 1 << 5,
    Viewport        = 1 << 6,

    Deinterlace     = 1 << 7,   // D3D11
    UpdatePS        = 1 << 8,   // Flyleaf
    UpdateVS        = 1 << 9,   // Flyleaf
    UpdateHDR       = 1 << 10,
    UpdatePano      = 1 << 11,  // Flyleaf - projection constants
    UpdateSwapChain = 1 << 12,  // SDR <-> HDR/scRGB output
    UpdateNvidiaSuperResolution = 1 << 13, // D3D11
}
