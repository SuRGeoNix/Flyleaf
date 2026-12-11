using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

using FlyleafLib.MediaFramework.MediaFrame;

namespace FlyleafLib.MediaFramework.MediaRenderer;

public unsafe partial class Renderer
{
    internal ID3D11Buffer           vertexBuffer;
    internal ID3D11InputLayout      inputLayout;
    internal ID3D11RasterizerState  rsStateHVFlip;
    internal ID3D11BlendState       blendStateAlpha;

    internal ID3D11VertexShader     vsMain;
    internal ID3D11VertexShader     vsSimple;
    internal ID3D11SamplerState     samplerLinear, samplerPoint;

    internal Dictionary<string, ID3D11PixelShader>
                    psShader = [];

    ID3D11Buffer    psBuffer;
    PSBufferType    psData    = new();

    ID3D11Buffer    hdrBuffer;
    HDRBufferType   hdrData   = new();
    bool            checkHDRConfig = true;

    ID3D11Buffer    doviBuffer;

    ID3D11Buffer    vsBuffer;
    VSBufferType    vsData    = new();
    bool            vflip;

    ID3D11Buffer    panoBuffer;
    PanoBufferType  panoData;
    Vector4         dualFisheyeSource;
    float           dualFisheyeLensAspect;
    VideoProjection activeProjection;
    float           boundProjectionAspect;

    ID3D11ShaderResourceView
                    iccSrv;
    ID3D11Texture2D iccTxt;
    static readonly nint    // TBR: But consider global support not just here* OpenMonitorProfile(SwapChain.Monitor.Hwnd)
                    iccDst  = NativeMethods.OpenSRgbProfile();

    static InputElementDescription[] inputElements =
    {
        new("POSITION", 0, Format.R32G32B32_Float,  0),
        new("TEXCOORD", 0, Format.R32G32_Float,     0),
    };
    static BufferDescription vertexBufferDesc = new()
    {
        BindFlags = BindFlags.VertexBuffer
    };
    static float[] vertexBufferData =
    [
        -1.0f,  -1.0f,  0,      0.0f, 1.0f,
        -1.0f,   1.0f,  0,      0.0f, 0.0f,
         1.0f,  -1.0f,  0,      1.0f, 1.0f,

         1.0f,  -1.0f,  0,      1.0f, 1.0f,
        -1.0f,   1.0f,  0,      0.0f, 0.0f,
         1.0f,   1.0f,  0,      1.0f, 0.0f
    ];
    static SamplerDescription samplerLinearDesc = new()
    {
        Filter          = Filter.MinMagMipLinear,
        AddressU        = TextureAddressMode.Clamp,
        AddressV        = TextureAddressMode.Clamp, 
        AddressW        = TextureAddressMode.Clamp,
        ComparisonFunc  = ComparisonFunction.Never,
        MinLOD          = 0,
        MaxLOD          = float.MaxValue
    };
    static SamplerDescription samplerPointDesc = new()
    {
        Filter          = Filter.MinMagMipPoint,
        AddressU        = TextureAddressMode.Clamp,
        AddressV        = TextureAddressMode.Clamp, 
        AddressW        = TextureAddressMode.Clamp,
        ComparisonFunc  = ComparisonFunction.Never,
        MinLOD          = 0,
        MaxLOD          = float.MaxValue
    };
    static BlendDescription blendDesc = new()
    {
        RenderTarget =
        {
            [0] = new()
            {
                BlendEnable           = true,
                SourceBlend           = Blend.SourceAlpha,
                DestinationBlend      = Blend.InverseSourceAlpha,
                BlendOperation        = BlendOperation.Add,
                SourceBlendAlpha      = Blend.One,
                DestinationBlendAlpha = Blend.InverseSourceAlpha,
                BlendOperationAlpha   = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All
            }
        }
    };

    static BufferDescription psDesc = new()
    {
        Usage           = ResourceUsage.Default,
        BindFlags       = BindFlags.ConstantBuffer,
        CPUAccessFlags  = CpuAccessFlags.None,
        ByteWidth       = (uint)sizeof(PSBufferType)
    };

    struct PSBufferType
    {
        public int   CoeffsIndex;
        public float Brightness;    // -0.5  to 0.5     (0.0 default)
        public float Contrast;      //  0.0  to 2.0     (1.0 default)
        public float Hue;           // -3.14 to 3.14    (0.0 default)

        public float Saturation;    //  0.0  to 2.0     (1.0 default)
        public float UVOffset;
        public Vector2 ChromaOffset;
        public Vector2 ChromaScale;
        public Vector2 ChromaMin;
        public Vector2 ChromaMax;
        public Vector2 ChromaTexel;
        public Vector4 ChromaField;
        public Vector4 PackScale;
        public Vector4 VideoBounds;
        public Vector4 Scale;
        public Vector4 ChromaViewBounds;
        public Vector2 VideoTexel;
        public int CubicUpscaling;
        public int Padding;

        public PSBufferType()
        {
            Brightness = 0;
            Contrast   = 1;
            Hue        = 0;
            Saturation = 1;
            VideoBounds= new(0, 0, 1, 1);
            Scale      = Vector4.One;
            Padding    = 0;
        }
    }

    static BufferDescription hdrDesc = new()
    {
        Usage           = ResourceUsage.Default,
        BindFlags       = BindFlags.ConstantBuffer,
        CPUAccessFlags  = CpuAccessFlags.None,
        ByteWidth       = (uint)sizeof(HDRBufferType)
    };

    struct HDRBufferType
    {
        public ToneSplineParams Spline; // 6 floats
        public float SourceMinNits;
        public float SourcePeakNits;

        public float TargetMinNits;
        public float TargetPeakNits;
        public int   NativeOutput;
        public float HLGGamma;

        public float BT1886BlackRoot;
        public float BT1886InvRange;
        public float GamutMinPQ;
        public float GamutInvRangePQ;

        public HDRBufferType()
        {
            TargetMinNits  = 0.203f;
            TargetPeakNits = 203;
            HLGGamma       = 1.2f * MathF.Pow(1.111f, MathF.Log2(TargetPeakNits / 1000.0f));
        }
    }

    struct ToneSplineParams
    {
        public float SrcPivot;
        public float DstPivot;
        public float Pa;
        public float Slope;

        public float Qa;
        public float Qb;
    }

    static BufferDescription vsDesc = new()
    {
        Usage           = ResourceUsage.Default,
        BindFlags       = BindFlags.ConstantBuffer,
        CPUAccessFlags  = CpuAccessFlags.None,
        ByteWidth       = (uint)sizeof(VSBufferType)
    };

    struct VSBufferType
    {
        public Matrix4x4    Matrix; // Rotation | HV Flip
        public Vector4      Crop;
        
        public VSBufferType()
        {
            Matrix  = Matrix4x4.Identity;
            Crop    = new(0, 0, 1, 1);
        }
    }

    static BufferDescription panoDesc = new()
    {
        Usage           = ResourceUsage.Default,
        BindFlags       = BindFlags.ConstantBuffer,
        CPUAccessFlags  = CpuAccessFlags.None,
        ByteWidth       = (uint)sizeof(PanoBufferType)
    };

    struct PanoBufferType
    {
        public Vector4 View;          // horizontal view slope, aspect correction, yaw radians, inverse lens half-FOV
        public Vector4 Rotation;      // cosine and sine of yaw, cosine and sine of pitch
        public Vector4 SourceRegion;
        public Vector4 FisheyeCircle; // center and radii in the visible source
        public QuadBufferViews Quad;
        public LensBufferType LeftLens, RightLens;
    }

    [InlineArray(4)]
    struct QuadBufferViews
    {
        QuadBufferView view;
    }

    struct QuadBufferView
    {
        public Vector4 View;      // sphere slope, or panorama angle center, angle span, radial center and depth
        public Vector4 Rotation;  // azimuth and pitch rotation for a sphere tile
    }

    struct LensBufferType
    {
        public Vector4 Circle;
        public Vector4 Limits;   // inverse half-FOV, cosine of half-FOV, cropped lens boundaries in texture UVs
        public Vector4 Right, Down, Forward;
    }

    void FLInit()
    {
        Debug.Assert(sizeof(PSBufferType)  % 16 == 0);
        Debug.Assert(sizeof(HDRBufferType) % 16 == 0);
        Debug.Assert(sizeof(VSBufferType)  % 16 == 0);
        Debug.Assert(sizeof(PanoBufferType)% 16 == 0);

        for (int i = 0; i < txtDesc.Length; i++)
        {   // TBR: For SW disposing per frame... Immutable might not worth it (D3 requires RenderTarget / Default usage)
            txtDesc[i].Usage                = ResourceUsage.Default;
            txtDesc[i].BindFlags            = BindFlags.ShaderResource | BindFlags.RenderTarget;
            txtDesc[i].SampleDescription    = new(1, 0);
            txtDesc[i].ArraySize            = 1;
            txtDesc[i].MipLevels            = 1;
        }

        for (int i = 0; i < txtDesc.Length; i++)
        {
            srvDesc[i].Texture2D        = new() { MipLevels = 1, MostDetailedMip = 0 };
            srvDesc[i].Texture2DArray   = new() { MipLevels = 1, ArraySize = 1 };
        }
    }

    void FLSetup()
    {
        vsBuffer        = device.CreateBuffer(vsDesc);
        psBuffer        = device.CreateBuffer(psDesc);
        hdrBuffer       = device.CreateBuffer(hdrDesc);
        doviBuffer      = device.CreateBuffer(doviDesc);
        panoBuffer      = device.CreateBuffer(panoDesc);
        vertexBuffer    = device.CreateBuffer<float>(vertexBufferData, vertexBufferDesc);
        inputLayout     = device.CreateInputLayout(inputElements, ShaderCompiler.VSBlob);
        samplerLinear   = device.CreateSamplerState(samplerLinearDesc);
        samplerPoint    = device.CreateSamplerState(samplerPointDesc);
        vsMain          = device.CreateVertexShader(ShaderCompiler.VSBlob);
        vsSimple        = device.CreateVertexShader(ShaderCompiler.VSSimpleBlob);
        rsStateHVFlip   = device.CreateRasterizerState(new(CullMode.None, FillMode.Solid));
        
        // Subtitle RGB has straight alpha and the swap chain is premultiplied.
        blendStateAlpha = device.CreateBlendState(blendDesc);
        psShader["rgba"]= ShaderCompiler.CompilePS(device, "rgba", "color = float4(Texture1.Sample(Sampler, input.Texture).rgba);");
        SetupHdrSubtitles();

        iccTxt          = device.CreateTexture2D(Format.R16G16B16A16_UNorm, 33 * 33, 33);
        iccSrv          = device.CreateShaderResourceView(iccTxt);
        context.PSSetShaderResource     (4, iccSrv);
        
        context.IASetVertexBuffer       (0, vertexBuffer, sizeof(float) * 5);
        context.IASetInputLayout        (inputLayout);
        context.IASetPrimitiveTopology  (PrimitiveTopology.TriangleList);
        context.PSSetConstantBuffer     (0, psBuffer);
        context.PSSetConstantBuffer     (1, hdrBuffer);
        context.PSSetConstantBuffer     (2, doviBuffer);
        context.PSSetConstantBuffer     (3, panoBuffer);
        context.UpdateSubresource       (hdrData, hdrBuffer);
        context.VSSetConstantBuffer     (0, vsBuffer);
        context.VSSetShader             (vsMain);
        context.PSSetSampler            (0, samplerLinear);

        FLFiltersSetup();
    }

    void FLSetViewport()
    {
        FLConfigureScaling();
        SetViewport(ControlWidth, ControlHeight);
        context.RSSetViewport(Viewport);

        var scale = FLApplyDownscalingFilter(FLGetScaling(Viewport));
        var cubicUpscaling = FLCubicUpscaling;
        if (psData.Scale != scale || psData.CubicUpscaling != cubicUpscaling)
        {
            psData.Scale = scale;
            psData.CubicUpscaling = cubicUpscaling;
            vpRequests |= VPRequestType.UpdatePS;
        }

        if (activeProjection != VideoProjection.None)
            vpRequests |= VPRequestType.UpdatePano;
    }

    bool FLCanScaleChroma => (psCase is PSCase.HW or PSCase.YUVSemiPlanar or PSCase.YUVPlanar) &&
        (scfg.PixelFormatDesc->log2_chroma_w, scfg.PixelFormatDesc->log2_chroma_h) is (1, 1) or (1, 0) or (0, 0);

    Vector2 scalingSourceSize, scalingChromaSize;
    bool scalingSwapAxes, scalingChromaDownscaleOnly;

    int FLCubicUpscaling => scalingSourceSize.X > 0 && ucfg.UpscalingFilter == VideoUpscalingFilter.CatmullRom ? 1 : 0;

    void FLConfigureScaling()
    {
        if (snapshot != null)
            snapshot.Scale = null;

        scalingSourceSize = scalingChromaSize = Vector2.Zero;
        // TODO: Validate Dolby Vision area downscaling against a linear-light reference after reshaping.
        // Start with Profiles 5 and 8. Verify base and enhancement layer alignment separately for FEL.
        if (rotation % 90 != 0 || VideoProcessor != VideoProcessors.Flyleaf || activeProjection != VideoProjection.None || isDovi ||
            splitFrameAlphaPosition != SplitFrameAlphaPosition.None ||
            scfg.FieldOrder != VideoFrameFormat.Progressive || psCase == PSCase.YUVPacked)
            return;

        scalingSwapAxes = rotation is 90 or 270;
        scalingSourceSize = new(VisibleWidth, VisibleHeight);
        scalingChromaDownscaleOnly = false;
        if (FLCanScaleChroma)
        {
            int shiftX = scfg.PixelFormatDesc->log2_chroma_w;
            int shiftY = scfg.PixelFormatDesc->log2_chroma_h;
            scalingChromaSize = scalingSourceSize / new Vector2(1u << shiftX, 1u << shiftY);
            scalingChromaDownscaleOnly = shiftX == 0 && shiftY == 0;
        }
    }

    Vector4 FLGetScaling(Viewport view)
    {
        if (scalingSourceSize.X <= 0 || view.Width <= 0 || view.Height <= 0)
            return Vector4.One;

        var output = scalingSwapAxes ? new Vector2(view.Height, view.Width) : new Vector2(view.Width, view.Height);
        var full = scalingSourceSize / output;
        var chroma = scalingChromaSize.X > 0 ? scalingChromaSize / output : Vector2.One;
        if (scalingChromaDownscaleOnly)
            chroma = Vector2.Max(chroma, Vector2.One);

        // On this pixel grid a 2x2 area average is one bilinear read. Chroma has its own grid,
        // and straight-alpha RGB/gray needs per-texel premultiplication even at an exact 2x reduction.
        if (rotation == 0 && scalingSourceSize == output * 2 &&
            view.X == MathF.Floor(view.X) && view.Y == MathF.Floor(view.Y) &&
            (scfg.ColorType == ColorType.YUV || !scfg.PixelFormatDesc->flags.HasFlag(PixFmtFlags.Alpha)))
            full = Vector2.One;

        // The area filter covers at most eight source texels per axis.
        return Vector4.Min(new(full.X, full.Y, chroma.X, chroma.Y), new Vector4(8.0f));
    }

    Vector4 FLApplyDownscalingFilter(Vector4 scale)
        => ucfg.DownscalingFilter == VideoDownscalingFilter.Bilinear ? Vector4.Min(scale, Vector4.One) : scale;

    void FLSetRotationFlip()
    {
        SetRotation();

        vsData.Matrix = Matrix4x4.CreateFromYawPitchRoll(0.0f, 0.0f, (float) (Math.PI / 180 * rotation));

        vflip = userVFlip ^ (VideoProcessor != VideoProcessors.SwsScale && scfg.VFlip);

        if (userHFlip || vflip)
        {
            vsData.Matrix *= Matrix4x4.CreateScale(userHFlip ? -1 : 1, vflip ? -1 : 1, 1);
            context.RSSetState(rsStateHVFlip);
        }
        else
            context.RSSetState(null);

        vpRequests |= VPRequestType.UpdateVS;
    }
    void FLSetCrop()
    {
        uint sourceWidth;
        uint sourceHeight;
        CropRect sourceCrop;

        if (VideoProcessor == VideoProcessors.SwsScale)
        {
            sourceWidth  = swsWidth;
            sourceHeight = swsHeight;
            sourceCrop   = swsCrop;
        }
        else
        {
            sourceWidth  = scfg.txtWidth;
            sourceHeight = scfg.txtHeight;
            sourceCrop   = scfg.Crop;
        }

        if (activeProjection is VideoProjection.DualFisheye or VideoProjection.DualFisheyePanorama)
        {
            // Lens calibration uses the source picture before the user crop, excluding decoder padding.
            dualFisheyeSource = new(sourceCrop.Left / (float)sourceWidth, sourceCrop.Top / (float)sourceHeight,
                (sourceWidth - sourceCrop.Right) / (float)sourceWidth, (sourceHeight - sourceCrop.Bottom) / (float)sourceHeight);
            dualFisheyeLensAspect = (sourceWidth - sourceCrop.Width) * 0.5f * scfg.SAR.Num /
                ((sourceHeight - sourceCrop.Height) * (float)scfg.SAR.Den);
            if (!float.IsFinite(dualFisheyeLensAspect) || dualFisheyeLensAspect <= 0)
                dualFisheyeLensAspect = 1;
        }

        crop = sourceCrop + userCrop;
        VisibleWidth  = sourceWidth  - crop.Width;
        VisibleHeight = sourceHeight - crop.Height;

        vsData.Crop = new()
        {
            X = crop.Left / (float)sourceWidth,
            Y = crop.Top  / (float)sourceHeight,
            Z = (sourceWidth  - crop.Right)  / (float)sourceWidth,
            W = (sourceHeight - crop.Bottom) / (float)sourceHeight
        };

        var alphaPos = splitFrameAlphaPosition;
        psData.VideoTexel = new(1.0f / sourceWidth, 1.0f / sourceHeight);
        var halfTexel = psData.VideoTexel * 0.5f;

        if (alphaPos != SplitFrameAlphaPosition.None)
        {
            bool split = psCase is PSCase.HW or PSCase.YUVSemiPlanar ||
                (psCase == PSCase.YUVPlanar && scfg.PixelPlanes < 4) ||
                (psCase == PSCase.SwsScale && scfg.ColorType == ColorType.YUV && scfg.PixelPlanes < 4);
            if (alphaPos is SplitFrameAlphaPosition.Left or SplitFrameAlphaPosition.Right)
            {
                VisibleWidth /= 2;
                if (split)
                    halfTexel.X *= 2;
            }
            else
            {
                VisibleHeight /= 2;
                if (split)
                    halfTexel.Y *= 2;
            }
        }

        // Keep the vertex crop at pixel boundaries and the filter inside the visible texel centers.
        var first = new Vector2(vsData.Crop.X, vsData.Crop.Y);
        var last = new Vector2(vsData.Crop.Z, vsData.Crop.W);
        halfTexel = Vector2.Min(halfTexel, (last - first) * 0.5f);
        first += halfTexel;
        last -= halfTexel;
        psData.VideoBounds = new(first.X, first.Y, last.X, last.Y);

        if (FLCanScaleChroma)
        {
            int shiftX = scfg.PixelFormatDesc->log2_chroma_w;
            int shiftY = scfg.PixelFormatDesc->log2_chroma_h;
            // Odd crop edges can cut through a chroma texel. Keep the samples that cover the visible luma.
            var chromaFirst = (new Vector2(crop.Left >> shiftX, crop.Top >> shiftY) + new Vector2(0.5f)) * psData.ChromaTexel;
            var chromaLast = (new Vector2(ChromaPlaneSize(sourceWidth - crop.Right, shiftX),
                                          ChromaPlaneSize(sourceHeight - crop.Bottom, shiftY)) - new Vector2(0.5f)) * psData.ChromaTexel;
            chromaLast = Vector2.Max(chromaFirst, chromaLast);
            psData.ChromaViewBounds = new(chromaFirst.X, chromaFirst.Y, chromaLast.X, chromaLast.Y);
        }

        SetVisibleSizeAndRatioHelper();

        vpRequests |= VPRequestType.Viewport | VPRequestType.UpdateVS | VPRequestType.UpdatePS;
    }

    internal void FLUpdateTargetNitsConfig(bool hdr)
    {
        if (hdr == hdrSwapchain && UsesDisplayMapping)
        {
            FLUpdateTargetNits();
            RenderRequest();
        }
        else
            checkHDRConfig = true;
    }
    void FLUpdateTargetNits()
    {
        checkHDRConfig = false;

        float autoTargetPeak;
        float autoTargetMin;
        float configTargetPeak;
        float configTargetMin;

        if (hdrSwapchain)
        {
            autoTargetPeak  = float.IsFinite(autoHDRPeakNits) && autoHDRPeakNits > 0 ? autoHDRPeakNits : 1000.0f;
            autoTargetMin   = float.IsFinite(autoHDRMinNits)  && autoHDRMinNits >= 0 ? autoHDRMinNits : 0.0f;
            configTargetPeak= ucfg.TargetHDRPeakNits;
            configTargetMin = ucfg.TargetHDRMinNits;
            hdrData.NativeOutput = 1;
        }
        else
        {
            autoTargetPeak  = float.IsFinite(autoSDRPeakNits) && autoSDRPeakNits > 0 ? autoSDRPeakNits : 203.0f;
            autoTargetMin   = float.IsFinite(autoSDRMinNits)  && autoSDRMinNits >= 0 ? autoSDRMinNits : 0.203f;
            configTargetPeak= ucfg.TargetSDRPeakNits;
            configTargetMin = ucfg.TargetSDRMinNits;
            hdrData.NativeOutput = 0;
        }

        var target = DisplayLuminanceRange.Resolve(configTargetMin, configTargetPeak, autoTargetMin, autoTargetPeak, hdrSwapchain);
        hdrData.TargetPeakNits = target.Peak;
        hdrData.TargetMinNits = target.Minimum;

        hdrData.BT1886BlackRoot= MathF.Pow(hdrData.TargetMinNits / hdrData.TargetPeakNits, 1.0f / 2.4f);
        hdrData.BT1886InvRange = 1.0f / (1.0f - hdrData.BT1886BlackRoot);

        if (hdrData.NativeOutput == 0)
            FLGamutUpdateTarget(isDovi && doviAppliedData?.IsCM4 == true
                ? doviAppliedData.SourceGamut : DoviTargetGamut.Unknown);

        hdrData.HLGGamma = hdrData.TargetPeakNits >= 400.0f && hdrData.TargetPeakNits <= 2000.0f ?
            1.2f + 0.42f * MathF.Log10(hdrData.TargetPeakNits / 1000.0f) :          // BT.2100-3
            1.2f * MathF.Pow(1.111f, MathF.Log2(hdrData.TargetPeakNits / 1000.0f)); // BT.2100-3 extended range

        if (hdrHasStats && (!isDovi || DoviUseHDRDetect || doviL1Nits == null))
        {
            FLHDRApply();
            Interlocked.And(ref pendingVPRequests, ~(int)VPRequestType.UpdateHDR);
        }
        else
            VPRequest(VPRequestType.UpdateHDR, execute: false);

        TargetDynamicRange = $"{(hdrSwapchain ? "HDR" : "SDR")} ({hdrData.TargetMinNits:F2}/{hdrData.TargetPeakNits:F0})";
        RaiseUI(nameof(TargetDynamicRange));
    }
    void FLSetPano360()
    {
        if (activeProjection == VideoProjection.None)
            return;

        const double degreesToRadians = Math.PI / 180;
        var pano = Pano360;
        var group = pano.GetView(activeProjection);
        double yaw = group.Yaw * degreesToRadians;
        double lensHalfFov = pano.FisheyeFov / 2;
        var (sinYaw, cosYaw) = Math.SinCos(yaw);
        var (sinPitch, cosPitch) = Math.SinCos(group.Pitch * degreesToRadians);
        float scaleX = (float)group.HorizontalSlope;
        float radius = (float)pano.FisheyeRadius * 0.5f;
        float sourceRatio = keepRatio > 0 ? (float)keepRatio : 1;

        panoData.View = new(scaleX, ProjectionAspectScale(Viewport.Width, Viewport.Height), (float)yaw,
            (float)(1 / (lensHalfFov * degreesToRadians)));
        panoData.Rotation = new((float)cosYaw, (float)sinYaw, (float)cosPitch, (float)sinPitch);
        panoData.FisheyeCircle = new((float)pano.FisheyeCenterX, (float)pano.FisheyeCenterY,
            radius * Math.Min(1, 1 / sourceRatio), radius * Math.Min(1, sourceRatio));
        panoData.SourceRegion = vsData.Crop;
        if (activeProjection is VideoProjection.FisheyeQuad or VideoProjection.FisheyeQuadPanorama)
        {
            for (int tile = 0; tile < 4; tile++)
            {
                var view = pano.GetQuadView(activeProjection, tile);
                double heading = (tile * 90 + group.Yaw + view.Yaw) * degreesToRadians;
                if (activeProjection == VideoProjection.FisheyeQuadPanorama)
                {
                    // Pan shifts the unwrap horizontally; tile order follows the original 90-degree sectors.
                    panoData.Quad[tile].View = new((float)(Math.PI + tile * Math.PI / 2 - yaw - view.Yaw * degreesToRadians),
                        (float)(Math.PI / (2 * view.Zoom)), (float)Pano360Config.PanoramaCenter(view), (float)(1 / view.Zoom));
                }
                else
                {
                    var (sinAzimuth, cosAzimuth) = Math.SinCos(-heading);
                    var (sinTilt, cosTilt) = Math.SinCos(pano.QuadPitch(group.Pitch, view) * degreesToRadians);
                    panoData.Quad[tile].View = new((float)(scaleX / view.Zoom), 0, 0, 0);
                    panoData.Quad[tile].Rotation = new((float)cosAzimuth, (float)sinAzimuth, (float)cosTilt, (float)sinTilt);
                }
            }
        }
        else if (activeProjection is VideoProjection.DualFisheye or VideoProjection.DualFisheyePanorama)
        {
            panoData.LeftLens = GetDualLens(pano.LeftLens, true);
            panoData.RightLens = GetDualLens(pano.RightLens, false);
        }
        context.UpdateSubresource(panoData, panoBuffer);
        boundProjectionAspect = panoData.View.Y;
    }

    LensBufferType GetDualLens(FisheyeLens lens, bool isLeft)
    {
        const double degrees = Math.PI / 180;
        float radius = (float)lens.Radius * 0.5f;
        var source = dualFisheyeSource;
        float halfWidth = (source.Z - source.X) * 0.5f;
        float left = isLeft ? source.X : source.X + halfWidth;
        float height = source.W - source.Y;
        double halfFov = lens.Fov * degrees * 0.5;
        var matrix = Matrix4x4.CreateFromYawPitchRoll((float)(lens.Yaw * degrees), (float)(lens.Pitch * degrees), (float)(lens.Roll * degrees));
        if (isLeft)
            matrix = Matrix4x4.CreateScale(-1, 1, -1) * matrix;

        return new()
        {
            Circle = new(left + (float)lens.CenterX * halfWidth, source.Y + (float)lens.CenterY * height,
                radius * Math.Min(1, 1 / dualFisheyeLensAspect) * halfWidth, radius * Math.Min(1, dualFisheyeLensAspect) * height),
            Limits = new((float)(1 / halfFov), (float)Math.Cos(halfFov),
                Math.Max(left, vsData.Crop.X), Math.Min(left + halfWidth, vsData.Crop.Z)),
            Right = new(matrix.M11, matrix.M21, matrix.M31, 0),
            Down = new(matrix.M12, matrix.M22, matrix.M32, 0),
            Forward = new(matrix.M13, matrix.M23, matrix.M33, 0)
        };
    }

    float ProjectionAspectScale(float width, float height)
    {
        if (activeProjection is VideoProjection.FisheyePanorama or VideoProjection.FisheyeQuadPanorama or VideoProjection.DualFisheyePanorama)
            return 1;

        float ratio = width > 0 && height > 0 ? width / height : 1.0f;
        // The camera's horizontal axis becomes vertical after an output quarter turn.
        return rotation is 90 or 270 ? ratio : 1 / ratio;
    }

    void FLBindProjectionViewport(Viewport viewport)
    {
        if (activeProjection == VideoProjection.None)
            return;

        float aspect = ProjectionAspectScale(viewport.Width, viewport.Height);
        if (aspect == boundProjectionAspect)
            return;

        var data = panoData;
        data.View.Y = aspect;
        context.UpdateSubresource(data, panoBuffer);
        boundProjectionAspect = aspect;
    }

    void FLProcessRequests()
    {
        while ((vpRequests = TakeVPRequests()) != VPRequestType.Empty)
        {
            if (vpRequests.HasFlag(VPRequestType.ReConfigVP))
            {
                VPRequest(vpRequests & ~VPRequestType.ReConfigVP, execute: false);
                VPSwitch();
                if (VideoProcessor == VideoProcessors.D3D11)
                    return;
                continue;
            }

            if (vpRequests.HasFlag(VPRequestType.BackColor))
                SetBackColor();

            if (vpRequests.HasFlag(VPRequestType.UpdateSwapChain))
                UpdateHDRSwapchain();

            if (vpRequests.HasFlag(VPRequestType.RotationFlip))
                FLSetRotationFlip();

            if (vpRequests.HasFlag(VPRequestType.Crop))
                FLSetCrop();

            if (vpRequests.HasFlag(VPRequestType.Resize))
                SetSize();

            if (vpRequests.HasFlag(VPRequestType.AspectRatio))
                SetAspectRatio();

            if (vpRequests.HasFlag(VPRequestType.Viewport))
                FLSetViewport();

            if (vpRequests.HasFlag(VPRequestType.UpdateVS))
                context.UpdateSubresource(vsData, vsBuffer);

            if (vpRequests.HasFlag(VPRequestType.UpdatePS))
                context.UpdateSubresource(psData, psBuffer);

            if (vpRequests.HasFlag(VPRequestType.UpdateHDR))
                context.UpdateSubresource(hdrData, hdrBuffer);

            if (vpRequests.HasFlag(VPRequestType.UpdatePano))
                FLSetPano360();
        }
    }
    void FLBindVideoFrame(VideoFrame frame, bool resetHDRDetect)
    {
        context.PSSetShaderResources(0, frame.SRV);
        bool felReady = felShaderEnabled && FLBindFEL(frame);

        if (!isPQSpline)
            return;

        if (resetHDRDetect)
            FLHDRDetectReset();

        if (isDovi)
            FLDoviApply(frame, felReady);
        else
            FLHDRDetect();
    }

    void FLRender(VideoFrame frame)
    {
        if (frame.SRV == null)
            return;

        PostProcessSurface surface = null;
        if (postProcessor != null && SwapChain.BackBuffer is { } backBuffer)
            surface = GetPostProcessSurface(false, backBuffer.Description.Width, backBuffer.Description.Height);

        var target = surface?.RTV ?? SwapChain.BackBufferRtv;

        context.OMSetRenderTargets(target);
        context.ClearRenderTargetView(target, ucfg.flBackColor);
        FLBindVideoFrame(frame, false);

        // HDRDetect may have restored the swapchain RTV.
        if (surface != null)
            context.OMSetRenderTargets(target);

        context.Draw(6, 0);

        if (surface != null)
        {
            if (!RunPostProcessor(surface, SwapChain.BackBufferRtv,
                surface.Width, surface.Height, Viewport, false))
            {
                context.OMSetRenderTargets(SwapChain.BackBufferRtv);
                context.ClearRenderTargetView(SwapChain.BackBufferRtv, ucfg.flBackColor);
                context.Draw(6, 0);
            }
            else
                context.OMSetRenderTargets(SwapChain.BackBufferRtv);
        }

        if (context2d != null)
            ucfg.OnD2DDraw(this, context2d);

        FLSubsRender(frame.Timestamp);
    }

    void FLRender(VideoFrame frame, ID3D11RenderTargetView rtv, Viewport view)
    {
        FLBindVideoFrame(frame, true);
        context.OMSetRenderTargets(rtv);
        context.RSSetViewport(view);
        try
        {
            FLBindProjectionViewport(view);
            context.Draw(6, 0);
        }
        finally { FLBindProjectionViewport(Viewport); }
    }

    bool FLApplySnapshotScaling(Snapshot snapshot)
    {
        var scale = FLApplyDownscalingFilter(snapshot.Scale ??= FLGetScaling(snapshot.view));
        // Standalone extractors can change the filter without a viewport request.
        var cubicUpscaling = FLCubicUpscaling;
        if (scale == psData.Scale && cubicUpscaling == psData.CubicUpscaling)
            return false;

        var snapshotData = psData;
        snapshotData.Scale = scale;
        snapshotData.CubicUpscaling = cubicUpscaling;
        context.UpdateSubresource(snapshotData, psBuffer);
        if (player == null)
            psData = snapshotData;

        return player != null;
    }

    void FLDispose()
    {   // Called by Device Dispose only* (shared lock)

        hdrSwapchain = false;
        hdrData.NativeOutput = 0;
        flUploadBuffer = null;

        foreach (var filter in ucfg.FLFilters.Values) filter.Dispose();
        SwsDispose();
        SubsDispose();
        FLHDRDispose();

        if (snapshot != null)
        {
            snapshot.Dispose();
            snapshot = null;
        }

        foreach(var shader in psShader.Values)
            shader.Dispose();
        psShader.Clear();
        psIdPrev = null;
        
        vsBuffer.       Dispose();
        psBuffer.       Dispose();
        hdrBuffer.      Dispose();
        doviBuffer.     Dispose();
        panoBuffer.     Dispose();
        inputLayout.    Dispose();
        vertexBuffer.   Dispose();
        samplerLinear.  Dispose();
        samplerPoint.   Dispose();
        vsMain.         Dispose();
        vsSimple.       Dispose();
        rsStateHVFlip.  Dispose();
        blendStateAlpha.Dispose();
        hdrSubtitleBuffer?.Dispose();
        hdrSubtitleBuffer = null;
        iccSrv.         Dispose();
        iccTxt.         Dispose();
        FLGamutDispose();
        checkHDRConfig = true;
    }
}
