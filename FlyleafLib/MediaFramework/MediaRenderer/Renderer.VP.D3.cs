using System.Runtime.InteropServices;

using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

using ID3D11VideoContext    = Vortice.Direct3D11.ID3D11VideoContext;
using ID3D11VideoDevice     = Vortice.Direct3D11.ID3D11VideoDevice;
using ID3D11Texture2D       = Vortice.Direct3D11.ID3D11Texture2D;
using ID3D11DeviceContext   = Vortice.Direct3D11.ID3D11DeviceContext;

using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaFrame;

namespace FlyleafLib.MediaFramework.MediaRenderer;

public unsafe partial class Renderer
{
    public bool                     D3Disposed      { get; private set; } = true;
    readonly object lockD3 = new();

    public VideoFrameFormat         FieldType       { get; private set; } = VideoFrameFormat.Progressive;
    public bool                     SuperResolution { get; private set; }
    /// <summary>Whether this renderer's NVIDIA adapter exposes the D3D11 super resolution extension.</summary>
    public bool                     SupportsNvidiaSuperResolution => !Disposed && vp != null && GPUAdapter?.Vendor == GPUVendor.Nvidia && superResNvidiaAvailable;

    internal void UpdateSuperResolution()
    {
        if (PreferredVideoProcessor == VideoProcessors.Auto && !VideoDecoder.HWAccelerated)
            VPSwitchCheck(VPRequestType.Viewport);
        else
            VPRequest(VPRequestType.Viewport);
    }

    /// <summary>Reapplies the playback request and refreshes the frame after the NVIDIA driver mode changes.</summary>
    public void RefreshNvidiaSuperResolution()
    {
        if (SupportsNvidiaSuperResolution && VideoProcessor == VideoProcessors.D3D11)
            VPRequest(VPRequestType.UpdateNvidiaSuperResolution);
    }

    ID3D11VideoDevice               vd;
    ID3D11VideoProcessor            vp;
    ID3D11VideoContext              vc;
    ID3D11VideoProcessorEnumerator  ve;
    ID3D11DeviceContext             d3PackContext;
    ID3DDeviceContextState          d3PackState;
    ID3D11Multithread               d3PackMultithread;
    ID3D11Buffer                    d3PackBuffer;
    readonly Dictionary<Format, bool> d3PackFormats = [];
    bool                            d3PackUnavailable;
    static readonly ID3D11ShaderResourceView[] d3PackUnboundPlanes = new ID3D11ShaderResourceView[4];
    D3PaddingSurface                d3Padding;
    bool                            d3ResiteChroma;
    static VideoProcessorContentDescription
                                    vped        = new()
    {   // TBR: should have max sizes here or possible fail on blt?
        Usage           = VideoUsage.PlaybackNormal,
        InputFrameFormat= VideoFrameFormat.Progressive,

        InputFrameRate  = new(1, 1),
        OutputFrameRate = new(1, 1),
        InputWidth      = 1,
        InputHeight     = 1,
        OutputWidth     = 1,
        OutputHeight    = 1,
    };
    static VideoProcessorOutputViewDescription  vpovd = new() { ViewDimension = VideoProcessorOutputViewDimension.Texture2D };

    VideoProcessorStream[]          vpsa        = [new() { Enable = true }];
    VideoProcessorInputViewDescription
                                    vpivd       = new()
        {
            FourCC          = 0, // TBR: if required to specify this (uint)Format.NV12,
            ViewDimension   = VideoProcessorInputViewDimension.Texture2D,
            Texture2D       = new() { MipSlice = 0, ArraySlice = 0 }
        };
    VideoProcessorColorSpace        d3ColorIn   = new() { Usage = 0, YCbCr_xvYCC = 0 };
    static VideoProcessorColorSpace d3ColorOut  = new()
    {
        Usage           = 0,
        RGB_Range       = 0,
        YCbCr_Matrix    = 1,
        YCbCr_xvYCC     = 0,
        Nominal_Range   = 2
    };
    ID3D11PixelShader               d3psY, d3psUV;
    string                          psYId, psYIdPrev, psUVId, psUVIdPrev;
    Texture2DDescription            d3txtDesc   = new()
    {
        Usage       = ResourceUsage.Default,
        BindFlags   = BindFlags.ShaderResource | BindFlags.RenderTarget,
        ArraySize   = 1,
        MipLevels   = 1,
        SampleDescription = new(1, 0)
    };
    RenderTargetViewDescription[]   d3rtvDesc   = new RenderTargetViewDescription[2];
    FillPlanesDelegate              D3FillPlanesStage;
    VideoProcessorRotation          d3Rotation  = VideoProcessorRotation.Identity;
    RawRect                         d3SourceRect;
    bool                            d3PaddedSource;
    D3PaddingBlit?                  d3PaddingBlit;

    readonly record struct D3PaddingBlit(uint Width, uint Height, Box ReadRegion, uint X, uint Y);

    internal struct D3PaddingSurface
    {
        internal ID3D11Texture2D Texture;
        internal ID3D11VideoProcessorOutputView Output;

        internal void Dispose()
        {
            Output?.Dispose();
            Texture?.Dispose();
            this = default;
        }
    }
    readonly record struct D3InputConfig(ColorSpaceType? ColorSpace, bool PackPlanes, bool ResiteChroma);

    bool                            d3CanPresent; // Don't render / present during out of bounds viewport

    void D3Init()
    {
        d3rtvDesc[0].ViewDimension = d3rtvDesc[1].ViewDimension = RenderTargetViewDimension.Texture2D;
        d3rtvDesc[0].Format = Format.R8_UNorm;
        d3rtvDesc[1].Format = Format.R8G8_UNorm;
        d3txtDesc.Format    = Format.NV12;
    }

    void D3Setup()
    {   // Called by Device Setup only* (shared lock)
        D3Disposed = false;

        var d3CacheEntry = D3CacheEntry.Get(GPUAdapter.Luid, out var needsFillUnlock);
        if (d3CacheEntry.Failed && !needsFillUnlock)
            return;

        try { vd = device.QueryInterface<ID3D11VideoDevice>(); } catch { vd = null; }
        if (vd == null)
        {
            if (needsFillUnlock) Monitor.Exit(d3CacheEntry);

            return;
        }
        
        try { vc = context.QueryInterface<ID3D11VideoContext>(); } catch { vc = null; }
        if (vc != null)
            if (vd.CreateVideoProcessorEnumerator   (ref vped, out ve).Success)    // TBR: vpcd config (maybe requires max sizes)
                vd.CreateVideoProcessor             (ve, 0, out vp);               // TBR: config for which rate index?

        if (vp == null)
        {
            if (ve != null) { ve.Dispose(); ve = null; }
            if (vc != null) { vc.Dispose(); vc = null; }

            if (needsFillUnlock) Monitor.Exit(d3CacheEntry);

            return;
        }

        if (CanTrace && needsFillUnlock) Log.Trace($"D3D11 Video Processor\r\n{GetDump()}");

        vc.VideoProcessorSetStreamAutoProcessingMode(vp, 0, false);
        vc.VideoProcessorSetOutputColorSpace(vp, d3ColorOut);
        vc.VideoProcessorSetOutputBackgroundColor(vp, false, ucfg.d3BackColor);

        if (FieldType != VideoFrameFormat.Progressive)
        {
            FieldType = VideoFrameFormat.Progressive;
            RaiseUI(nameof(FieldType));
        }

        if (SuperResolution)
        {
            SuperResolution = false;
            RaiseUI(nameof(SuperResolution));
        }

        D3FiltersSetup(d3CacheEntry, needsFillUnlock);
        FFmpegSetup();
    }

    bool D3Config(AVFrame* frame, D3InputConfig input)
    {
        d3ResiteChroma = input.ResiteChroma;
        if (VideoDecoder.HWAccelerated)
            D3HWConfig();
        else
            D3SWConfig(frame);

        D3Deinterlace(); // TBR: maybe request instead?

        if (scfg.ColorRange == ColorRange.Full)
        {
            d3ColorIn.RGB_Range     = 0;
            d3ColorIn.Nominal_Range = 2;
        }
        else
        {
            d3ColorIn.RGB_Range     = 1;
            d3ColorIn.Nominal_Range = 1;
        }

        d3ColorIn.YCbCr_Matrix = scfg.ColorSpace != ColorSpace.BT601 ? 1u : 0u;

        if (input.ColorSpace is { } colorSpace)
        {
            using var videoContext = vc.QueryInterfaceOrNull<ID3D11VideoContext1>();
            videoContext.VideoProcessorSetStreamColorSpace1(vp, 0, colorSpace);
            videoContext.VideoProcessorSetOutputColorSpace1(vp, ColorSpaceType.RgbFullG22NoneP709);
        }
        else
        {
            vc.VideoProcessorSetStreamColorSpace(vp, 0, d3ColorIn);
            vc.VideoProcessorSetOutputColorSpace(vp, d3ColorOut);
        }

        return true;
    }

    D3InputConfig? D3SelectInput(VideoFrameFormat fieldType)
    {
        var desc = scfg.PixelFormatDesc;
        bool hw = VideoDecoder.HWAccelerated;
        if (scfg.ColorType != ColorType.YUV)
            return hw || scfg.ColorType == ColorType.RGB ? new D3InputConfig() : null;

        if (!hw && scfg.PixelFormat is AVPixelFormat.Uyvy422 or AVPixelFormat.Yvyu422)
            return null;

        bool packSoftware = !hw && scfg.PixelPlanes > 1;
        Format format = hw ? ffTextureDesc.Format : packSoftware ? Format.NV12 : Format.YUY2;
        D3InputConfig input = new(null, packSoftware, false);
        if (packSoftware)
        {
            if (!D3CanPackPlanes(format))
                return null;

            if (desc->log2_chroma_w != 1 ||
                (desc->log2_chroma_h != 1 && scfg.FieldOrder != VideoFrameFormat.Progressive))
                return input with { ResiteChroma = true };
        }

        if (scfg.ChromaLocation == AVChromaLocation.Unspecified || (desc->log2_chroma_w == 0 && desc->log2_chroma_h == 0))
            return input;

        // The SW upload averages the two rows when packing 4:2:2 into 4:2:0.
        var location = scfg.ChromaLocation;
        if (desc->log2_chroma_h == 0 && location is AVChromaLocation.Left or AVChromaLocation.Topleft or AVChromaLocation.Bottomleft)
            location = AVChromaLocation.Left;

        bool full = scfg.ColorRange == ColorRange.Full;
        ColorSpaceType? nativeColorSpace = (location, scfg.ColorSpace, scfg.HDRFormat, full) switch
        {
            (AVChromaLocation.Left, ColorSpace.BT601, HDRFormat.None, false) => ColorSpaceType.YcbcrStudioG22LeftP601,
            (AVChromaLocation.Left, ColorSpace.BT601, HDRFormat.None, true) => ColorSpaceType.YcbcrFullG22LeftP601,
            (AVChromaLocation.Left, ColorSpace.BT709, HDRFormat.None, false) => ColorSpaceType.YcbcrStudioG22LeftP709,
            (AVChromaLocation.Left, ColorSpace.BT709, HDRFormat.None, true) => ColorSpaceType.YcbcrFullG22LeftP709,
            (AVChromaLocation.Left, ColorSpace.BT2020, HDRFormat.None, false) => ColorSpaceType.YcbcrStudioG22LeftP2020,
            (AVChromaLocation.Left, ColorSpace.BT2020, HDRFormat.None, true) => ColorSpaceType.YcbcrFullG22LeftP2020,
            (AVChromaLocation.Left, ColorSpace.BT2020, HDRFormat.HDR10, false) => ColorSpaceType.YcbcrStudioG2084LeftP2020,
            (AVChromaLocation.Topleft, ColorSpace.BT2020, HDRFormat.None, false) => ColorSpaceType.YcbcrStudioG22TopLeftP2020,
            (AVChromaLocation.Topleft, ColorSpace.BT2020, HDRFormat.HDR10, false) => ColorSpaceType.YcbcrStudioG2084TopLeftP2020,
            (AVChromaLocation.Topleft, ColorSpace.BT2020, HDRFormat.HLG, false) => ColorSpaceType.YcbcrStudioGhlgTopLeftP2020,
            (AVChromaLocation.Topleft, ColorSpace.BT2020, HDRFormat.HLG, true) => ColorSpaceType.YcbcrFullGhlgTopLeftP2020,
            (AVChromaLocation.Center, ColorSpace.BT601, HDRFormat.None, true) => ColorSpaceType.YcbcrFullG22NoneP709X601,
            _ => null
        };

        if (nativeColorSpace is { } colorSpace && D3SupportsInputColorSpace(format, colorSpace))
            return input with { ColorSpace = colorSpace };

        // The legacy SDR path assumes left siting. Normalize other positions in the input planes.
        if (scfg.HDRFormat != HDRFormat.None || scfg.ColorSpace == ColorSpace.BT2020)
            return null;
        if (location == AVChromaLocation.Left)
            return input;
        if (format is (Format.NV12 or Format.P010 or Format.P016) && D3CanPackPlanes(format))
            return input with { PackPlanes = true, ResiteChroma = true };

        // Keep D3D11 deinterlacing for SDR input that the processor can read directly.
        if (fieldType != VideoFrameFormat.Progressive &&
            ve.CheckVideoProcessorFormat(format, out var support).Success && (support & VideoProcessorFormatSupport.Input) != 0)
            return input;

        return null;
    }

    bool D3SupportsInputColorSpace(Format format, ColorSpaceType colorSpace)
    {
        using var videoContext = vc.QueryInterfaceOrNull<ID3D11VideoContext1>();
        using var enumerator = ve.QueryInterfaceOrNull<ID3D11VideoProcessorEnumerator1>();
        if (videoContext == null || enumerator == null)
            return false;

        try
        {
            var output = (Format)ucfg.SwapChainFormat;
            const ColorSpaceType outputSpace = ColorSpaceType.RgbFullG22NoneP709;
            return enumerator.CheckVideoProcessorFormatConversion(format, colorSpace, output, outputSpace) &&
                (output == Format.B8G8R8A8_UNorm ||
                 enumerator.CheckVideoProcessorFormatConversion(format, colorSpace, Format.B8G8R8A8_UNorm, outputSpace));
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            return false;
        }
    }

    bool D3CanPackPlanes(Format format)
    {
        if (d3PackUnavailable)
            return false;

        if (!d3PackFormats.TryGetValue(format, out bool supported))
            d3PackFormats[format] = supported = D3ProbePackFormat(format);
        return supported;
    }

    bool D3ProbePackFormat(Format format)
    {
        try
        {
            var test = d3txtDesc;
            test.Width = test.Height = 16;
            test.Format = format;
            using var texture = device.CreateTexture2D(test);
            using var luma = device.CreateRenderTargetView(texture, D3PlaneTarget(format, false));
            using var chroma = device.CreateRenderTargetView(texture, D3PlaneTarget(format, true));
            var view = vpivd;
            view.Texture2D.ArraySlice = 0;
            using var input = vd.CreateVideoProcessorInputView(texture, ve, view);
            return true;
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            return false;
        }
    }

    bool D3EnsurePackPipeline()
    {
        lock (lockD3)
        {
            if (d3PackContext != null)
                return true;
            if (d3PackUnavailable)
                return false;

            try
            {
                d3PackBuffer = device.CreateBuffer(psDesc);
                if (!D3TryInitPackState())
                    d3PackContext = device.CreateDeferredContext();
                return true;
            }
            catch (SharpGen.Runtime.SharpGenException)
            {
                d3PackUnavailable = true;
                return false;
            }
            finally
            {
                if (d3PackContext == null)
                {
                    d3PackBuffer?.Dispose();
                    d3PackBuffer = null;
                }
            }
        }
    }

    bool D3TryInitPackState()
    {
        using var device1 = device.QueryInterfaceOrNull<ID3D11Device1>();
        if (device1 == null)
            return false;

        var pack = context.QueryInterfaceOrNull<ID3D11DeviceContext1>();
        if (pack == null)
            return false;

        ID3DDeviceContextState state = null;
        ID3D11Multithread multithread = null;
        try
        {
            state = device1.CreateDeviceContextState<ID3D11Device1>(CreateDeviceContextStateFlags.None, [FeatureLevel], out _);
            multithread = device.QueryInterface<ID3D11Multithread>();
            multithread.Enter();
            try
            {
                using var previous = pack.SwapDeviceContextState(state);
                try { D3SetPackPipeline(pack); }
                finally { pack.SwapDeviceContextState(previous).Dispose(); }
            }
            finally { multithread.Leave(); }

            d3PackState = state;
            d3PackMultithread = multithread;
            d3PackContext = pack;
            return true;
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            return false;
        }
        finally
        {
            if (d3PackState == null)
            {
                state?.Dispose();
                multithread?.Dispose();
                pack.Dispose();
            }
        }
    }

    void D3SetPackPipeline(ID3D11DeviceContext pack)
    {
        pack.IASetVertexBuffer(0, vertexBuffer, sizeof(float) * 5);
        pack.IASetInputLayout(inputLayout);
        pack.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        pack.VSSetShader(vsSimple);
        pack.PSSetConstantBuffer(0, d3PackBuffer);
        pack.PSSetSampler(0, samplerLinear);
    }

    RenderTargetViewDescription D3PlaneTarget(Format format, bool chroma)
    {
        var desc = d3rtvDesc[chroma ? 1 : 0];
        if (format != Format.NV12)
            desc.Format = chroma ? Format.R16G16_UNorm : Format.R16_UNorm;
        return desc;
    }
    bool D3HWConfig()
    {
        d3PaddedSource = false;
        d3txtDesc.Format = ffTextureDesc.Format;
        d3txtDesc.Width = scfg.txtWidth;
        d3txtDesc.Height = scfg.txtHeight;

        if (d3ResiteChroma)
        {
            FLHWConfig(); // Set the decoder texture plane views used by the packing shaders.
            D3ConfigurePlaneShaders(PSCase.HW);
        }

        FillPlanes  = D3HWFillPlanes;
        psCase      = PSCase.HWD3;

        return true;
    }
    bool D3SWConfig(AVFrame* frame)
    {
        if (scfg.ColorType == ColorType.RGB && scfg.PixelFormat != AVPixelFormat.RGBA)
        {   // TBR: re-ordered RGB offsets?* extra pass*
            SwsConfig(frame);
            canFL = false;
        }
        else
            FLSwsConfig(frame);

        vpivd.Texture2D.ArraySlice = 0;

        D3FillPlanesStage   = FillPlanes;
        FillPlanes          = D3SWFillPlanes;
        var layout          = psCase;
        psCase              = PSCase.SWD3;
        d3txtDesc.Format    = Format.NV12;
        d3txtDesc.Width     = ChromaPlaneSize(scfg.txtWidth, 1) * 2;
        d3txtDesc.Height    = ChromaPlaneSize(scfg.txtHeight, 1) * 2;
        d3PaddedSource      = layout is PSCase.YUVSemiPlanar or PSCase.YUVPlanar &&
            (d3txtDesc.Width != scfg.txtWidth || d3txtDesc.Height != scfg.txtHeight);

        if (layout is PSCase.YUVSemiPlanar or PSCase.YUVPlanar)
            D3ConfigurePlaneShaders(layout);

        return true;
    }

    void D3ConfigurePlaneShaders(PSCase layout)
    {
        PSBufferType packData = new();
        if (d3ResiteChroma)
        {
            FLConfigureChromaSiting(layout, ref packData);
            packData.UVOffset = 0.5f / scfg.txtWidth;
        }

        int chromaShiftX = scfg.PixelFormatDesc->log2_chroma_w;
        int chromaShiftY = scfg.PixelFormatDesc->log2_chroma_h;
        float chromaExtentX = ChromaPlaneSize(scfg.txtWidth, chromaShiftX) << chromaShiftX;
        float chromaExtentY = ChromaPlaneSize(scfg.txtHeight, chromaShiftY) << chromaShiftY;
        // The aligned destination extends the source grid by at most one luma row or column.
        // Clamp sampling repeats that edge in the padding. A direct UV copy uses the chroma extent.
        packData.PackScale = new(d3txtDesc.Width / (float)scfg.txtWidth, d3txtDesc.Height / (float)scfg.txtHeight,
                                 d3txtDesc.Width / chromaExtentX, d3txtDesc.Height / chromaExtentY);
        context.UpdateSubresource(packData, d3PackBuffer);

        const string yShader = "color = float4(Texture1.Sample(Sampler, input.Texture * Config.packScale.xy).r, 0, 0, 1);";
        psYId = "d3y";
        if (psYId != psYIdPrev)
            D3SetPSY(psYId, yShader);

        bool fields = d3ResiteChroma && scfg.FieldOrder != VideoFrameFormat.Progressive;
        string code = d3ResiteChroma ? "SampleLeftChroma({0}, input.Texture * Config.packScale.xy)"
                                     : "{0}.Sample(Sampler, input.Texture * Config.packScale.zw)";
        string uv = string.Format(code, "Texture2");
        bool swapped = layout == PSCase.YUVSemiPlanar && scfg.PixelComps[1].offset > scfg.PixelComps[2].offset;
        string chroma = layout == PSCase.YUVPlanar
            ? $"{uv}.r, {string.Format(code, "Texture3")}.r"
            : $"{uv}.{(swapped ? "gr" : "rg")}";
        psUVId = $"d3uv{layout}{swapped}{d3ResiteChroma}{fields}";
        if (psUVId != psUVIdPrev)
            D3SetPSUV(psUVId, $"color = float4({chroma}, 0, 1);", fields ? ["dChromaFields"] : null);
    }

    VideoFrame D3HWFillPlanes(ref AVFrame* frame)
    {
        if (frame->data[0] != ffTexture.NativePointer)
        {
            Log.Error($"[V] Frame Dropped (Invalid HW Texture Pointer)");
            av_frame_unref(frame);
            return null;
        }

        VideoFrame mFrame = new()
        {
            AVFrame     = frame,
            Timestamp   = (long)(frame->pts * scfg.Timebase) - VideoDecoder.Demuxer.StartTime
        };

        D3BindHardwareInput(mFrame);
        frame = av_frame_alloc();
        return mFrame;
    }

    void D3BindHardwareInput(VideoFrame frame)
    {
        var slice = (uint)frame.AVFrame->data[1];
        if (!d3ResiteChroma)
        {
            vpivd.Texture2D.ArraySlice = slice;
            frame.VPIV = vd.CreateVideoProcessorInputView(ffTexture, ve, vpivd);
            return;
        }

        srvDesc[0].Texture2DArray.FirstArraySlice = srvDesc[1].Texture2DArray.FirstArraySlice = slice;
        using var y = device.CreateShaderResourceView(ffTexture, srvDesc[0]);
        using var uv = device.CreateShaderResourceView(ffTexture, srvDesc[1]);
        D3AttachPackedSurface(frame, D3PackSurface([y, uv]));
    }
    VideoFrame D3SWFillPlanes(ref AVFrame* frame)
    {
        var mFrame = D3FillPlanesStage(ref frame);
        if (mFrame == null)
            return null;

        if (txtDesc[0].Format == Format.YUY2 || txtDesc[0].Format == Format.R8G8B8A8_UNorm) // TBR: Direct YUY2 | RGBA
        {
            // TODO: Convert to NV12 as well in Pixel Shader to support better quality on D3 | https://github.com/SuRGeoNix/Flyleaf/issues/658
            mFrame.VPIV = vd.CreateVideoProcessorInputView(mFrame.Texture[0], ve, vpivd);
            return mFrame;
        }

        ID3D11Texture2D packed;
        try { packed = D3PackSurface(mFrame.SRV); }
        finally { mFrame.Dispose(); }
        D3AttachPackedSurface(mFrame, packed);
        return mFrame;
    }

    ID3D11Texture2D D3PackSurface(ID3D11ShaderResourceView[] planes)
    {
        var surface = device.CreateTexture2D(d3txtDesc);
        try
        {
            using var rtvY = device.CreateRenderTargetView(surface, D3PlaneTarget(d3txtDesc.Format, false));
            using var rtvUV = device.CreateRenderTargetView(surface, D3PlaneTarget(d3txtDesc.Format, true));
            if (d3PackState != null)
            {
                var pack = (ID3D11DeviceContext1)d3PackContext;
                // Keep the swap and both draws atomic with respect to the immediate context.
                d3PackMultithread.Enter();
                try
                {
                    using var previous = pack.SwapDeviceContextState(d3PackState);
                    try { D3DrawPack(pack, planes, rtvY, rtvUV); }
                    finally
                    {
                        pack.UnsetRenderTargets();
                        pack.PSSetShaderResources(0, d3PackUnboundPlanes);
                        pack.SwapDeviceContextState(previous).Dispose();
                    }
                }
                finally { d3PackMultithread.Leave(); }
            }
            else
            {
                var pack = d3PackContext;
                D3SetPackPipeline(pack);
                D3DrawPack(pack, planes, rtvY, rtvUV);
                pack.FinishCommandList(false, out var commands).CheckError();
                using (commands)
                    context.ExecuteCommandList(commands, true);
            }
            return surface;
        }
        catch
        {
            surface.Dispose();
            throw;
        }
    }

    void D3DrawPack(ID3D11DeviceContext pack, ID3D11ShaderResourceView[] planes,
        ID3D11RenderTargetView rtvY, ID3D11RenderTargetView rtvUV)
    {
        pack.PSSetShaderResources(0, planes);
        pack.OMSetRenderTargets(rtvY);
        pack.RSSetViewport(0, 0, d3txtDesc.Width, d3txtDesc.Height);
        pack.PSSetShader(d3psY);
        pack.Draw(6, 0);

        pack.OMSetRenderTargets(rtvUV);
        pack.RSSetViewport(0, 0, d3txtDesc.Width >> 1, d3txtDesc.Height >> 1);
        pack.PSSetShader(d3psUV);
        pack.Draw(6, 0);
    }

    void D3AttachPackedSurface(VideoFrame frame, ID3D11Texture2D surface)
    {
        try
        {
            vpivd.Texture2D.ArraySlice = 0;
            frame.VPIV = vd.CreateVideoProcessorInputView(surface, ve, vpivd);
            frame.Texture = [surface];
        }
        catch
        {
            surface.Dispose();
            throw;
        }
    }

    void D3SetPSY(string uniqueId, ReadOnlySpan<char> sampleHLSL)
    {
        if (!psShader.TryGetValue(psYId, out var shader))
        {
            shader = ShaderCompiler.CompilePS(device, uniqueId, sampleHLSL);
            psShader[psYId] = shader;
        }

        d3psY       = shader;
        psYIdPrev   = psYId;
    }
    void D3SetPSUV(string uniqueId, ReadOnlySpan<char> sampleHLSL, List<string> defines)
    {
        if (!psShader.TryGetValue(psUVId, out var shader))
        {
            shader = ShaderCompiler.CompilePS(device, uniqueId, sampleHLSL, defines);
            psShader[psUVId] = shader;
        }

        d3psUV      = shader;
        psUVIdPrev  = psUVId;
    }

    void D3SetViewport(int width, int height, bool refreshNvidiaSuperResolution)
    {   // NOTE: D3 expects even width/height for output/dst (it will crop it internally)
        SetViewport(width, height);

        Viewport view = Viewport;

        bool quarterTurn = rotation is 90 or 270;
        var sourceWidth = quarterTurn ? VisibleHeight : VisibleWidth;
        var sourceHeight = quarterTurn ? VisibleWidth : VisibleHeight;

        if (IsSuperResolutionRequestedForInput() && (view.Width > sourceWidth || view.Height > sourceHeight))
            EnableSuperRes(refreshNvidiaSuperResolution);
        else
            DisableSuperRes();

        d3CanPresent = D3ApplyViewport(view, width, height, out d3PaddingBlit);
    }

    bool D3ApplyViewport(Viewport view, int width, int height, out D3PaddingBlit? padding)
    {
        padding = null;
        int right   = (int)(view.X + view.Width);
        int bottom  = (int)(view.Y + view.Height);

        if (view.Width < 1 || view.Y >= height || view.X >= width || bottom <= 0 || right <= 0)
            return false;

        RawRect dst = new(
                Math.Max((int)view.X, 0),
                Math.Max((int)view.Y, 0),
                Math.Min(right      , width),
                Math.Min(bottom     , height));
            
        double croppedWidth     = VisibleWidth;
        double croppedHeight    = VisibleHeight;
        int dstWidth            = dst.Right  - dst.Left;
        int dstHeight           = dst.Bottom - dst.Top;

        int     cropLeft,   cropTop,    cropRight,  cropBottom;
        int     srcLeft,    srcTop,     srcRight,   srcBottom;
        double  scaleX,     scaleY,     scaleXRot,  scaleYRot;

        if (d3Rotation == VideoProcessorRotation.Identity)
        {
            cropLeft    = view.X < 0 ? (int)(-view.X) : 0;
            cropTop     = view.Y < 0 ? (int)(-view.Y) : 0;

            scaleX      = croppedWidth  / view.Width;
            scaleY      = croppedHeight / view.Height;

            srcLeft     = (int)(crop.Left + cropLeft * scaleX);
            srcTop      = (int)(crop.Top  + cropTop  * scaleY);
            srcRight    = srcLeft + (int)(dstWidth  * scaleX);
            srcBottom   = srcTop  + (int)(dstHeight * scaleY);
        }
        else if (d3Rotation == VideoProcessorRotation.Rotation180)
        {
            cropRight   = right  > width  ? right  - width  : 0;
            cropBottom  = bottom > height ? bottom - height : 0;

            scaleX      = croppedWidth  / view.Width;
            scaleY      = croppedHeight / view.Height;
                
            srcLeft     = (int)(crop.Left + cropRight  * scaleX);
            srcTop      = (int)(crop.Top  + cropBottom * scaleY);
            srcRight    = srcLeft + (int)(dstWidth  * scaleX);
            srcBottom   = srcTop  + (int)(dstHeight * scaleY);
        }
        else if (d3Rotation == VideoProcessorRotation.Rotation90)
        {
            cropTop     = view.Y < 0 ? (int)(-view.Y) : 0;
            cropRight   = right > width ? right - width : 0;

            scaleXRot   = croppedWidth  / view.Height;
            scaleYRot   = croppedHeight / view.Width;
                
            srcLeft     = (int)(crop.Left + cropTop    * scaleXRot);
            srcTop      = (int)(crop.Top  + cropRight  * scaleYRot);
            srcRight    = srcLeft + (int)(dstHeight * scaleXRot);
            srcBottom   = srcTop  + (int)(dstWidth  * scaleYRot);
        }
        else if (d3Rotation == VideoProcessorRotation.Rotation270)
        {
            cropLeft    = view.X < 0 ? (int)(-view.X) : 0;
            cropBottom  = bottom > height ? bottom - height : 0;

            scaleXRot   = croppedWidth  / view.Height;
            scaleYRot   = croppedHeight / view.Width;
                
            srcLeft     = (int)(crop.Left + cropBottom * scaleXRot);
            srcTop      = (int)(crop.Top  + cropLeft   * scaleYRot);
            srcRight    = srcLeft + (int)(dstHeight * scaleXRot);
            srcBottom   = srcTop  + (int)(dstWidth  * scaleYRot);
        }
        else
            srcLeft = srcTop = srcRight = srcBottom = 0;
            
        d3SourceRect = new(
            Math.Max(srcLeft    , 0),
            Math.Max(srcTop     , 0),
            Math.Min(srcRight   , (int)(scfg.txtWidth - crop.Right)),
            Math.Min(srcBottom  , (int)(scfg.txtHeight - crop.Bottom)));
            
        padding = D3SetBlitRects(dst, new(0, 0, width, height));
        return true;
    }

    D3PaddingBlit? D3SetBlitRects(RawRect destination, RawRect target)
    {
        var source = d3SourceRect;
        D3PaddingBlit? padding = null;
        bool clipPadding = d3PaddedSource &&
            ((source.Left | source.Top | source.Right | source.Bottom) & 1) != 0 &&
            source.Right > source.Left && source.Bottom > source.Top;
        if (clipPadding)
        {
            // Some video processors round NV12 source rectangles down to even coordinates.
            // Render the complete aligned rectangle, then copy its visible part to the RGB output.
            int left = source.Left & 1, top = source.Top & 1;
            int right = source.Right & 1, bottom = source.Bottom & 1;
            bool rotated = d3Rotation is VideoProcessorRotation.Rotation90 or VideoProcessorRotation.Rotation270;
            int srcWidth = source.Right - source.Left, srcHeight = source.Bottom - source.Top;
            double scaleX = (destination.Right - destination.Left) / (double)(rotated ? srcHeight : srcWidth);
            double scaleY = (destination.Bottom - destination.Top) / (double)(rotated ? srcWidth : srcHeight);
            var (padLeft, padTop, padRight, padBottom) = d3Rotation switch
            {
                VideoProcessorRotation.Rotation90  => (bottom, left, top, right),
                VideoProcessorRotation.Rotation180 => (right, bottom, left, top),
                VideoProcessorRotation.Rotation270 => (top, right, bottom, left),
                _ => (left, top, right, bottom)
            };

            source = new(source.Left - left, source.Top - top, source.Right + right, source.Bottom + bottom);
            int x = (int)Math.Ceiling(padLeft * scaleX), y = (int)Math.Ceiling(padTop * scaleY);
            int rightEdge = x + destination.Right - destination.Left, bottomEdge = y + destination.Bottom - destination.Top;
            int width = rightEdge + (int)Math.Ceiling(padRight * scaleX);
            int height = bottomEdge + (int)Math.Ceiling(padBottom * scaleY);
            padding = new((uint)width, (uint)height, new(x, y, 0, rightEdge, bottomEdge, 1),
                          (uint)destination.Left, (uint)destination.Top);
            target = destination = new(0, 0, width, height);
        }

        vc.VideoProcessorSetStreamSourceRect(vp, 0, true, source);
        vc.VideoProcessorSetStreamDestRect  (vp, 0, true, destination);
        vc.VideoProcessorSetOutputTargetRect(vp, true, target);
        return padding;
    }
    void D3SetSize()
    {
        if (!SwapChain.CanPresent)
            return;

        SwapChain.VPOV?.Dispose();
        SwapChain.VPOV = null;
        SetSize();
        SwapChain.VPOV = vd.CreateVideoProcessorOutputView(SwapChain.BackBuffer, ve, vpovd);
        vc.VideoProcessorSetOutputTargetRect(vp, true, new(0, 0, ControlWidth, ControlHeight));
    }
    void D3SetRotationFlip()
    {
        SetRotation();
        d3Rotation = ToD3Rotation();
        vc.VideoProcessorSetStreamRotation(vp, 0, true, d3Rotation);

        VideoProcessorRotation ToD3Rotation()
        {
            if (rotation < 45 || rotation > 315)
                return VideoProcessorRotation.Identity;

            if (rotation < 135)
                return VideoProcessorRotation.Rotation90;

            if (rotation < 225)
                return VideoProcessorRotation.Rotation180;

            return VideoProcessorRotation.Rotation270;
        }
    }
    void D3SetCrop()
    {
        crop            = scfg.Crop + userCrop;
        VisibleWidth    = scfg.txtWidth  - crop.Width;
        VisibleHeight   = scfg.txtHeight - crop.Height;
        d3SourceRect = new((int)crop.Left, (int)crop.Top, (int)(crop.Left + VisibleWidth), (int)(crop.Top + VisibleHeight));

        SetVisibleSizeAndRatioHelper();

        vpRequests |=  VPRequestType.Viewport;
    }
    void D3Deinterlace()
    {
        FieldType = DeInterlace == DeInterlace.Auto ? scfg.FieldOrder : (VideoFrameFormat)DeInterlace;
        vc.VideoProcessorSetStreamFrameFormat(vp, 0, FieldType);
        RaiseUI(nameof(FieldType));
    }

    #region Super Resolution
    // Higher bit depths and RGB are opt-in because inputs outside the default have crashed in the vendor extension.
    bool IsSuperResolutionRequestedForInput() =>
        ucfg.SuperResolution && !scfg.PixelFormatDesc->flags.HasFlag(PixFmtFlags.Pal) &&
        (scfg.PixelComp0Depth == 8 || (ucfg.SuperResolutionAllowHigherBitDepths && scfg.PixelComp0Depth > 8)) &&
        (scfg.ColorType == ColorType.YUV || (ucfg.SuperResolutionAllowRgb && scfg.ColorType == ColorType.RGB));

    [StructLayout(LayoutKind.Sequential)]
    struct SuperResNvidia(bool enable)
    {
        uint version = 0x1;
        uint method  = 0x2;
        uint enabled = enable ? 1u : 0u;
    }
    static readonly SuperResNvidia  SuperResEnabledNvidia   = new(true);
    static readonly SuperResNvidia  SuperResDisabledNvidia  = new(false);
    static readonly Guid            GUID_SUPERRES_NVIDIA    = Guid.Parse("d43ce1b3-1f4b-48ac-baee-c3c25375e6f7");
    bool superResNvidiaAvailable;

    [StructLayout(LayoutKind.Sequential)]
    struct SuperResIntel
    {
        public IntelFunction    function;
        public IntPtr           param;
    }
    enum IntelFunction : uint
    {
        kIntelVpeFnVersion  = 0x01,
        kIntelVpeFnMode     = 0x20,
		kIntelVpeFnScaling  = 0x37
    }
    static readonly Guid            GUID_SUPERRES_INTEL     = Guid.Parse("edd1d4b9-8659-4cbc-a4d6-9831a2163ac3");

    void EnableSuperRes(bool refreshNvidia)
    {
        if (SuperResolution && (!refreshNvidia || gpuAdapter.Vendor != GPUVendor.Nvidia))
            return;

        if (gpuAdapter.Vendor == GPUVendor.Nvidia)
        {
            if (!superResNvidiaAvailable)
                return;

            fixed (SuperResNvidia* ptr = &SuperResEnabledNvidia)
                if (vc.VideoProcessorSetStreamExtension(vp, 0, GUID_SUPERRES_NVIDIA, (uint)sizeof(SuperResNvidia), (nint)ptr).Failure)
                    return;
        }
        else if (gpuAdapter.Vendor == GPUVendor.Intel)
        {
            if (!UpdateSuperResIntel(true))
                return;
        }
        else
            return;

        if (!SuperResolution)
        {
            SuperResolution = true;
            RaiseUI(nameof(SuperResolution));
        }
    }

    void DisableSuperRes()
    {
        if (!SuperResolution)
            return;

        SuperResolution = false;
        RaiseUI(nameof(SuperResolution));

        if (GPUAdapter.Vendor == GPUVendor.Nvidia)
            fixed (SuperResNvidia* ptr = &SuperResDisabledNvidia)
                vc.VideoProcessorSetStreamExtension(vp, 0, GUID_SUPERRES_NVIDIA, (uint)sizeof(SuperResNvidia), (nint)ptr);
        else if (GPUAdapter.Vendor == GPUVendor.Intel)
            UpdateSuperResIntel(false);
    }

    bool UpdateSuperResIntel(bool enabled)
    {
        uint param = 3; // kIntelVpeVersion3
        SuperResIntel intel = new() { function = IntelFunction.kIntelVpeFnVersion, param = (nint)(&param) };
        if (vc.VideoProcessorSetOutputExtension(vp, GUID_SUPERRES_INTEL, (uint)sizeof(SuperResIntel), (nint)(&intel)).Failure)
            return false;

        intel.function = IntelFunction.kIntelVpeFnMode;
        param = enabled ? 1u : 0u; // kIntelVpeModePreproc : kIntelVpeModeNone
        if (vc.VideoProcessorSetOutputExtension(vp, GUID_SUPERRES_INTEL, (uint)sizeof(SuperResIntel), (nint)(&intel)).Failure)
            return false;

        intel.function = IntelFunction.kIntelVpeFnScaling;
        param = enabled ? 2u : 0u; // kIntelVpeScalingSuperResolution : kIntelVpeScalingDefault
        var result = vc.VideoProcessorSetStreamExtension(vp, 0, GUID_SUPERRES_INTEL, (uint)sizeof(SuperResIntel), (nint)(&intel));
        if (result.Failure && enabled)
        {
            intel.function = IntelFunction.kIntelVpeFnMode;
            param = 0; // kIntelVpeModeNone
            vc.VideoProcessorSetOutputExtension(vp, GUID_SUPERRES_INTEL, (uint)sizeof(SuperResIntel), (nint)(&intel));
        }
        return result.Success;
    }
    #endregion

    void D3ProcessRequests()
    {
        while ((vpRequests = TakeVPRequests()) != VPRequestType.Empty)
        {
            if (vpRequests.HasFlag(VPRequestType.ReConfigVP))
            {
                VPRequest(vpRequests & ~VPRequestType.ReConfigVP, execute: false);
                VPSwitch();
                if (VideoProcessor != VideoProcessors.D3D11)
                    return;
                continue;
            }

            if (vpRequests.HasFlag(VPRequestType.BackColor))
                SetBackColor();

            if (vpRequests.HasFlag(VPRequestType.UpdateSwapChain))
                UpdateHDRSwapchain();

            if (vpRequests.HasFlag(VPRequestType.RotationFlip))
                D3SetRotationFlip();

            if (vpRequests.HasFlag(VPRequestType.Crop))
                D3SetCrop();

            if (vpRequests.HasFlag(VPRequestType.Resize))
                D3SetSize();

            if (vpRequests.HasFlag(VPRequestType.AspectRatio))
                SetAspectRatio();

            bool refreshNvidiaSuperResolution = vpRequests.HasFlag(VPRequestType.UpdateNvidiaSuperResolution);
            if (vpRequests.HasFlag(VPRequestType.Viewport) || refreshNvidiaSuperResolution)
                D3SetViewport(ControlWidth, ControlHeight, refreshNvidiaSuperResolution);

            if (vpRequests.HasFlag(VPRequestType.Deinterlace))
                D3Deinterlace();
        }
    }
    void D3Render(VideoFrame frame, bool secondField)
    {
        if (frame.VPIV == null)
            return; // TODO: when we dispose on switch

        /* [Undocumented Deinterlace]
         * Currently we don't use Past/Future frames so we consider only Bob/Weave methods (we also consider that are supported by D3D11VP)
         * For Bob -double rate- we set the second field (InputFrameOrField/OutputIndex)
         * TODO: Bring secondField to renderer so Render refreshes can work also with it (maybe ShowFrameX too)
         * TBR: Vortice bug with Past / Future surfaces (no support for now - only useful for deinterlace?*)
         */
        vpsa[0].InputSurface= frame.VPIV;
        vpsa[0].OutputIndex = vpsa[0].InputFrameOrField = secondField ? 1u : 0u;

        PostProcessSurface surface = null;
        if (postProcessor != null && SwapChain.BackBuffer is { } backBuffer)
            surface = GetPostProcessSurface(false, backBuffer.Description.Width, backBuffer.Description.Height);

        D3Blt(surface?.VPOV ?? SwapChain.VPOV, surface?.Texture ?? SwapChain.BackBuffer,
              surface?.RTV ?? SwapChain.BackBufferRtv, d3PaddingBlit, ref d3Padding);

        if (surface != null)
        {
            if (!RunPostProcessor(surface, SwapChain.BackBufferRtv, surface.Width, surface.Height, Viewport, false))
                D3Blt(SwapChain.VPOV, SwapChain.BackBuffer, SwapChain.BackBufferRtv, d3PaddingBlit, ref d3Padding);

            context.OMSetRenderTargets(SwapChain.BackBufferRtv);
        }

        if (context2d != null)
            ucfg.OnD2DDraw(this, context2d);

        D3SubsRender(frame.Timestamp);
    }
    void D3Render(ID3D11VideoProcessorInputView srv, ID3D11VideoProcessorOutputView output,
                  ID3D11Texture2D texture, ID3D11RenderTargetView rtv, RawRect view, bool secondField = false)
    {
        var padding = D3SetBlitRects(view, view);

        vpsa[0].InputSurface= srv;
        vpsa[0].OutputIndex = vpsa[0].InputFrameOrField = secondField ? 1u : 0u;
        D3Blt(output, texture, rtv, padding, ref d3Padding);
    }

    void D3Blt(ID3D11VideoProcessorOutputView output, ID3D11Texture2D texture,
               ID3D11RenderTargetView rtv, D3PaddingBlit? padding, ref D3PaddingSurface cache)
    {
        if (padding is not { } region)
        {
            vc.VideoProcessorBlt(vp, output, 0, 1, vpsa);
            return;
        }

        Format format = texture.Description.Format;
        if (cache.Texture?.Description is not { } desc || desc.Width != region.Width ||
            desc.Height != region.Height || desc.Format != format)
        {
            cache.Dispose();
            var padded = device.CreateTexture2D(format, region.Width, region.Height, bindFlags: BindFlags.RenderTarget);
            try { cache.Output = vd.CreateVideoProcessorOutputView(padded, ve, vpovd); }
            catch { padded.Dispose(); throw; }
            cache.Texture = padded;
        }

        vc.VideoProcessorBlt(vp, cache.Output, 0, 1, vpsa).CheckError();
        context.ClearRenderTargetView(rtv, ucfg.flBackColor);
        context.CopySubresourceRegion(texture, 0, region.X, region.Y, 0, cache.Texture, 0, region.ReadRegion);
    }

    void D3Dispose()
    {   // Called by Device Dispose only* (shared lock)
        if (D3Disposed)
            return;

        D3Disposed = true;
        foreach (var filter in ucfg.D3Filters.Values) filter.Dispose();
        NotifyFiltersChanged();

        FFmpegDispose();

        d3Padding.Dispose();

        lock (lockD3)
        {
            d3PackFormats.Clear();
            d3PackUnavailable = false;
            d3PackContext?.Dispose(); d3PackContext = null;
            d3PackState?.Dispose(); d3PackState = null;
            d3PackMultithread?.Dispose(); d3PackMultithread = null;
            d3PackBuffer?.Dispose(); d3PackBuffer = null;

            if (vp != null)
            {
                vp.Dispose(); vp = null;
                ve.Dispose(); ve = null;
                vc.Dispose(); vc = null;
                vd.Dispose(); vd = null;
            }
        }

        psYIdPrev = psUVIdPrev = null;
    }

    string GetDump()
    {
        string dump = "";
        var vpCaps  = ve.VideoProcessorCaps;

        dump += $"=====================================================\r\n";
        dump += $"MaxInputStreams           {vpCaps.MaxInputStreams}\r\n";
        dump += $"MaxStreamStates           {vpCaps.MaxStreamStates}\r\n";

        dump += $"\n[Video Processor Device Caps]\r\n";
        foreach (var cap in Enum.GetValues<VideoProcessorDeviceCaps>())
            dump += $"{cap,-25} {((vpCaps.DeviceCaps & cap) != 0 ? "yes" : "no")}\r\n";

        dump += $"\n[Video Processor Feature Caps]\r\n";
        foreach (var cap in Enum.GetValues<VideoProcessorFeatureCaps>())
            dump += $"{cap,-25} {((vpCaps.FeatureCaps & cap) != 0 ? "yes" : "no")}\r\n";

        dump += $"\n[Video Processor Stereo Caps]\r\n";
        foreach (var cap in Enum.GetValues<VideoProcessorStereoCaps>())
            dump += $"{cap,-25} {((vpCaps.StereoCaps & cap) != 0 ? "yes" : "no")}\r\n";

        dump += $"\n[Video Processor Input Format Caps]\r\n";
        foreach (var cap in Enum.GetValues<VideoProcessorFormatCaps>())
            dump += $"{cap,-25} {((vpCaps.InputFormatCaps & cap) != 0 ? "yes" : "no")}\r\n";

        dump += $"\n[Video Processor Filter Caps]\r\n";
        
        foreach (VideoProcessorFilterCaps filter in D3CacheEntry.AllFilterCaps)
            if ((vpCaps.FilterCaps & filter) != 0)
            {
                ve.GetVideoProcessorFilterRange(ToVideoProcessorFilter(filter), out var range);
                dump += $"{filter,-25} [{range.Minimum,6} - {range.Maximum,4}] | x{range.Multiplier,4} | *{range.Default}\r\n";
            }
            else
                dump += $"{filter,-25} no\r\n";

        dump += $"\n[Video Processor Auto Stream Caps]\r\n";
        foreach (var cap in Enum.GetValues<VideoProcessorAutoStreamCaps>())
            dump += $"{cap,-25} {((vpCaps.AutoStreamCaps & cap) != 0 ? "yes" : "no")}\r\n";

        for (uint i = 0; i < vpCaps.RateConversionCapsCount; i++)
        {
            ve.GetVideoProcessorRateConversionCaps(i, out var rcCap);
            var pCaps = (VideoProcessorProcessorCaps) rcCap.ProcessorCaps;

            dump += $"\n[Video Processor Rate Conversion Caps #{i}]\r\n";

            dump += $"\n\t[Video Processor Rate Conversion Caps]\r\n";
            var fields = typeof(VideoProcessorRateConversionCaps).GetFields();
            foreach (var field in fields)
                dump += $"\t{field.Name,-35} {field.GetValue(rcCap)}\r\n";

            dump += $"\n\t[Video Processor Processor Caps]\r\n";
            foreach (var cap in Enum.GetValues<VideoProcessorProcessorCaps>())
                dump += $"\t{cap,-35} {(((VideoProcessorProcessorCaps)rcCap.ProcessorCaps & cap) != 0 ? "yes" : "no")}\r\n";
        }

        return dump;
    }
}
