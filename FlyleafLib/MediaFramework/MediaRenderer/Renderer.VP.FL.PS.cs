using System.Buffers.Binary;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaFrame;

using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;
using static FlyleafLib.Utils.NativeMethods;

namespace FlyleafLib.MediaFramework.MediaRenderer;

public unsafe partial class Renderer
{
    public string           DynamicRange        { get; private set; }
    public string           TargetDynamicRange  { get; private set; }

    static string[] pixelOffsets = ["r", "g", "b", "a"];

    internal const string dYUVLimited       = "dYUVLimited";
    internal const string dYUVFull          = "dYUVFull";
    internal const string dYUV16            = "dYUV16";

    internal const string dBT1886ToLinear   = "dBT1886ToLinear";
    internal const string dBT2020           = "dBT2020";
    internal const string dHLG              = "dHLG";
    internal const string dPQSpline         = "dPQSpline";
    internal const string dDovi             = "dDovi";
    internal const string dDoviMSDetail     = "dDoviMSDetail";
    internal const string dDoviFEL          = "dDoviFEL";

    internal const string dFilters          = "dFilters";
    internal const string dPanoWrap         = "dPanoWrap";
    internal const string dPano360          = "dPano360";
    internal const string dFisheye          = "dFisheye";
    internal const string dFisheyePanorama  = "dFisheyePanorama";
    internal const string dFisheyeQuad      = "dFisheyeQuad";
    internal const string dDualFisheye      = "dDualFisheye";
    internal const string dICC              = "dICC";
    internal const string dChromaFields     = "dChromaFields";
    internal const string dOddPackedWidth   = "dOddPackedWidth";

    List<string> defines = [];

    static ReadOnlySpan<char> HWSAMPLE => @"
color = float4(
    SampleVideo(Texture1, input.Texture, videoUV).r,
    SampleVideoChroma(Texture2, input.Texture).rg,
    1.0f);
";
    Texture2DDescription[]          txtDesc     = new Texture2DDescription[4];              // SW Textures (TODO: Array)
    ShaderResourceViewDescription[] srvDesc     = new ShaderResourceViewDescription[4];     // SW / HW SRV Desc
    SubresourceData[]               subData     = new SubresourceData[1];                   // SW -> HW DataPointer / RowPitch

    enum SWUploadConversion { None, Swap16, Swap32, RGB24, RGB48, RGB48Swap16 }
    SWUploadConversion flUploadConversion;
    readonly int[] flUploadSourcePitch = new int[4];
    byte[] flUploadBuffer;

    PSCase  psCase;
    string  psId, psIdPrev;
    nint    iccSrc;
    bool    isPQSpline;
    internal bool isDovi;
    bool    felShaderEnabled;

    bool    UsesDisplayMapping => defines.Contains(dBT2020);
    bool    UsesNits           => isPQSpline || defines.Contains(dHLG);
    bool    CanHDRDisplay      => VideoProcessor == VideoProcessors.Flyleaf && ucfg.AllowHDRSwapchain && displayHDREnabled && UsesNits;

    bool FLSwsConfig(AVFrame* frame)
    {
        psCase  = PSCase.None;
        psId    = "";
        defines = [];

        if (scfg.FieldOrder != VideoFrameFormat.Progressive && scfg.ColorType == ColorType.YUV &&
            scfg.PixelFormatDesc->log2_chroma_h != 0)
        {
            defines.Add(dChromaFields);
            psId += "I";
        }

        if (felShaderEnabled)
        {   // Release the previous EL surfaces when leaving the P7 shader.
            context.PSSetShaderResource(2, null);
            context.PSSetShaderResource(3, null);
            felShaderEnabled = false;
        }

        activeProjection = Pano360.Projection;
        if (activeProjection != VideoProjection.None)
        {
            psId += "P";
            defines.Add(dPano360);
            if (activeProjection == VideoProjection.Equirectangular)
            {
                // Split-alpha sampling uses subregions of the source; retain its existing sampler.
                if (splitFrameAlphaPosition == SplitFrameAlphaPosition.None)
                {
                    psId += "W";
                    defines.Add(dPanoWrap);
                }
            }
            else if (activeProjection is VideoProjection.DualFisheye or VideoProjection.DualFisheyePanorama)
            {
                psId += "D2";
                defines.Add(dDualFisheye);
                if (activeProjection == VideoProjection.DualFisheyePanorama)
                {
                    psId += "U";
                    defines.Add(dFisheyePanorama);
                }
            }
            else
            {
                psId += "F";
                defines.Add(dFisheye);
                if (activeProjection is VideoProjection.FisheyePanorama or VideoProjection.FisheyeQuadPanorama)
                {
                    psId += "U";
                    defines.Add(dFisheyePanorama);
                }
                if (activeProjection is VideoProjection.FisheyeQuad or VideoProjection.FisheyeQuadPanorama)
                {
                    psId += "Q";
                    defines.Add(dFisheyeQuad);
                }
            }
        }

        if (hasFLFilters) // TODO: fix vp switch when set filters or unset*
        {
            psId += "-";
            defines.Add(dFilters);
        }

        isDovi = canFL && VideoProcessor != VideoProcessors.SwsScale && FLDoviSupported();
        bool iccApplied = false;

        if (!isDovi && scfg.iccData != null && iccDst != 0 && (iccSrc = OpenColorProfile(scfg.iccData)) != 0)
        {
            var iccTransform = CreateTransform(iccSrc, iccDst);
            if (iccTransform != 0)
            {
                var iccLut = CreateIccLut(iccTransform);
                if (iccLut.Length > 0)
                {
                    try
                    {
                        psId += "i";
                        defines.Add(dICC);
                        fixed (ushort* ptr = iccLut)
                            context.UpdateSubresource(iccTxt, 0, null, (nint)ptr, 33 * 33 * 4 * sizeof(ushort), 0);
                        iccApplied = true;
                        scfg.HDRFormat = HDRFormat.None; // should keep this local
                    } catch { }
                }
                DeleteColorTransform(iccTransform);
            }
            CloseColorProfile(iccSrc);
        }

        if (isDovi)
        {
            psId += "v";
            defines.Add(dBT2020);
            defines.Add(dDovi);
            defines.Add(dPQSpline);
            isPQSpline = true;
            FLHDRDetectReset();
            FLDoviReset(frame);
            if (CanTrace)
                Log.Trace(FLDoviDump(frame));

            DynamicRange = $"DοVi{(scfg.DoviProfile != -1 ? $" {scfg.DoviProfile}.{scfg.DoviCompatibility}" : "")}";
        }
        else if (scfg.ColorSpace == ColorSpace.BT2020 && !iccApplied)
        {
            defines.Add(dBT2020);

            if (scfg.HDRFormat == HDRFormat.None)
            {
                psId += "b";
                defines.Add(dBT1886ToLinear);
            }
            else if (scfg.HDRFormat == HDRFormat.HLG)
            {
                psId += "g";
                defines.Add(dHLG);
                DynamicRange = "HLG";
            }
            else // HDR10 / HDR10+
            {
                psId += "p";
                defines.Add(dPQSpline);
                isPQSpline = true;
                FLHDRDetectReset();
                DynamicRange = "HDR10";
            }
        }

        if (checkHDRConfig && UsesDisplayMapping)
            FLUpdateTargetNits();

        if (canFL && VideoProcessor != VideoProcessors.SwsScale)
        {
            if (VideoDecoder.HWAccelerated) // VP can be D3D11 but never with VA*?
                FLHWConfig();
            else
            {
                FLSWConfig();

                if (psCase == PSCase.None)
                {
                    // TBR: Fallback (recursion for psId/defines mainly*?) | TBR: if enabled (maybe only for Y210? old GPUs?)
                    // if (txtDesc[0].Format != Format.Unknown && !device.CheckFormatSupport(txtDesc[0].Format).HasFlag(FormatSupport.Texture2D)) \ Log.Warn($"GPU does not support {txtDesc[0].Format} texture format");
                    if (VideoProcessor != VideoProcessors.D3D11)
                    {   // Might use D3SWS | D3FL separate video processors*
                        VideoProcessor = VideoProcessors.SwsScale;
                        RaiseUI(nameof(VideoProcessor));
                        Log.Warn($"Preparing planes for {scfg.PixelFormatStr} with {VideoProcessor} (SwsScale fallback)");
                    }

                    canFL = false;
                    return FLSwsConfig(frame);
                }
            }
        }
        else
            SwsConfig(frame);

        return true;
    }
    bool FLHWConfig()
    {
        FillPlanes = FLHWFillPlanes;

        psCase = PSCase.HW;
        psId  += "1";

        if (scfg.ColorRange == ColorRange.Limited)
            defines.Add(dYUVLimited);
        else
        {
            psId += "f";
            defines.Add(dYUVFull);
        }

        if (scfg.ColorSpace == ColorSpace.BT709)
            psData.CoeffsIndex = 1;
        else if (scfg.ColorSpace == ColorSpace.BT2020)
            psData.CoeffsIndex = 0;
        else
            psData.CoeffsIndex = 2;

        if (scfg.PixelComp0Depth > 8)
        {
            psId += "x";
            defines.Add(dYUV16);
            srvDesc[0].Format = Format.R16_UNorm;
            srvDesc[1].Format = Format.R16G16_UNorm;
        }
        else
        {
            srvDesc[0].Format = Format.R8_UNorm;
            srvDesc[1].Format = Format.R8G8_UNorm;
        }

        srvDesc[0].ViewDimension = srvDesc[1].ViewDimension = ShaderResourceViewDimension.Texture2DArray;

        switch (splitFrameAlphaPosition)
        {
            case SplitFrameAlphaPosition.None:
                // Spatial tone-detail sampling currently exists only on the unsplit HW Y/UV path.
                if (isDovi)
                {
                    if (scfg.DoviProfile == 7)
                    {
                        felShaderEnabled = true;
                        defines.Add(dDoviFEL);
                        psId += "e";
                    }
                    defines.Add(dDoviMSDetail);
                    psId += "m";
                }
                SetPS(HWSAMPLE, defines);
                break;

            case SplitFrameAlphaPosition.Left:
                psId += "l";
                SetPS(@"
color.rgb = float3(
Texture1.Sample(Sampler, float2(0.5 + (videoUV.x / 2), videoUV.y)).r,
SampleSplitChroma(Texture2, float2(0.5 + (input.Texture.x / 2), input.Texture.y), float2(0.5, 0), float2(1, 1)).rg);" +
SampleSplitFrameAlpha("videoUV.x / 2", "videoUV.y"), defines);
                break;

                case SplitFrameAlphaPosition.Right:
                psId += "r";
                SetPS(@"
color.rgb = float3(
Texture1.Sample(Sampler, float2(videoUV.x / 2, videoUV.y)).r,
SampleSplitChroma(Texture2, float2(input.Texture.x / 2, input.Texture.y), float2(0, 0), float2(0.5, 1)).rg);" +
SampleSplitFrameAlpha("0.5 + (videoUV.x / 2)", "videoUV.y"), defines);
                break;

                case SplitFrameAlphaPosition.Top:
                psId += "t";
                SetPS(@"
color.rgb = float3(
Texture1.Sample(Sampler, float2(videoUV.x, 0.5 + (videoUV.y / 2))).r,
SampleSplitChroma(Texture2, float2(input.Texture.x, 0.5 + (input.Texture.y / 2)), float2(0, 0.5), float2(1, 1)).rg);" +
SampleSplitFrameAlpha("videoUV.x", "videoUV.y / 2"), defines);
                break;

                case SplitFrameAlphaPosition.Bottom:
                psId += "b";
                SetPS(@"
color.rgb = float3(
Texture1.Sample(Sampler, float2(videoUV.x, videoUV.y / 2)).r,
SampleSplitChroma(Texture2, float2(input.Texture.x, input.Texture.y / 2), float2(0, 0), float2(1, 0.5)).rg);" +
SampleSplitFrameAlpha("videoUV.x", "0.5 + (videoUV.y / 2)"), defines);
                break;
        }

        return true;
    }

    AVPixelFormat FLSWUploadFormat(out SWUploadConversion conversion)
    {
        conversion = SWUploadConversion.None;
        var format = scfg.PixelFormat;
        if (!scfg.PixelFormatDesc->flags.HasFlag(PixFmtFlags.Be))
        {
            conversion = format switch
            {
                AVPixelFormat.RGB24 or AVPixelFormat.BGR24 => SWUploadConversion.RGB24,
                AVPixelFormat.RGB48LE or AVPixelFormat.BGR48LE => SWUploadConversion.RGB48,
                _ => SWUploadConversion.None
            };
            return format;
        }

        format = av_pix_fmt_swap_endianness(format);
        if (format == AVPixelFormat.None)
            return format;

        switch (format)
        {
            case AVPixelFormat.RGB48LE:
            case AVPixelFormat.BGR48LE:
                conversion = SWUploadConversion.RGB48Swap16;
                return format;
            case AVPixelFormat.RGB444LE:
            case AVPixelFormat.BGR444LE:
            case AVPixelFormat.RGB555LE:
            case AVPixelFormat.BGR555LE:
            case AVPixelFormat.RGB565LE:
            case AVPixelFormat.BGR565LE:
            case AVPixelFormat.RGBA64LE:
            case AVPixelFormat.BGRA64LE:
            case AVPixelFormat.RGBAF16LE:
            case AVPixelFormat.Ya16le:
            case AVPixelFormat.Yaf16le:
            case AVPixelFormat.Y210le:
            case AVPixelFormat.Y212le:
            case AVPixelFormat.Y216le:
                conversion = SWUploadConversion.Swap16;
                return format;
            case AVPixelFormat.X2RGB10LE:
            case AVPixelFormat.X2BGR10LE:
            case AVPixelFormat.RGBAF32LE:
            case AVPixelFormat.Yaf32le:
                conversion = SWUploadConversion.Swap32;
                return format;
        }

        var desc = av_pix_fmt_desc_get(format);
        int depth = scfg.PixelComp0Depth;
        bool isFloat = desc->flags.HasFlag(PixFmtFlags.Float);
        bool gray = scfg.ColorType == ColorType.Gray && scfg.PixelPlanes == 1;
        if ((desc->flags & (PixFmtFlags.Bitstream | PixFmtFlags.Bayer)) != 0 ||
            (!gray && !desc->flags.HasFlag(PixFmtFlags.Planar)))
            return AVPixelFormat.None;

        bool floatSamples = isFloat && (depth is 16 or 32) &&
            (gray || (scfg.ColorType == ColorType.RGB && scfg.PixelPlanes >= 3));
        if (!floatSamples && (isFloat || depth is <= 8 or > 16))
            return AVPixelFormat.None;

        // The native shader layouts use one word per component, with two interleaved words for UV.
        int wordBytes = floatSamples && depth == 32 ? sizeof(uint) : sizeof(ushort);
        for (int i = 0; i < desc->nb_components; i++)
        {
            var component = desc->comp[i];
            int wordsPerTexel = scfg.PixelPlanes == 2 && component.plane == 1 ? 2 : 1;
            if (component.step != wordBytes * wordsPerTexel || component.offset % wordBytes != 0 || component.depth != depth)
                return AVPixelFormat.None;
        }

        conversion = wordBytes == sizeof(uint) ? SWUploadConversion.Swap32 : SWUploadConversion.Swap16;
        return format;
    }

    bool FLSWConfig()
    {
        var format = FLSWUploadFormat(out flUploadConversion);
        bool ret;

        if (scfg.ColorType == ColorType.YUV)
            ret = FLSWYUVConfig(format);
        else if (scfg.ColorType == ColorType.RGB)
            ret = FLSWRGBConfig(format);
        else
            ret = FLSWGrayConfig();

        for (int i = 0; i < scfg.PixelPlanes; i++)
            srvDesc[i].ViewDimension = ShaderResourceViewDimension.Texture2D;

        if (psCase != PSCase.None && flUploadConversion != SWUploadConversion.None)
        {
            int bufferSize = 0;
            for (int i = 0; i < scfg.PixelPlanes; i++)
            {
                int sourcePitch = av_image_get_linesize(scfg.PixelFormat, (int)scfg.txtWidth, i);
                if (sourcePitch <= 0)
                {
                    psCase = PSCase.None;
                    return false;
                }

                flUploadSourcePitch[i] = sourcePitch;
                bufferSize = Math.Max(bufferSize, checked(FLSWConvertedPitch(sourcePitch) * (int)txtDesc[i].Height));
            }
            if (flUploadBuffer == null || flUploadBuffer.Length < bufferSize)
                flUploadBuffer = GC.AllocateUninitializedArray<byte>(bufferSize);

            FillPlanes = FLSWFillPlanesConverted;
        }
        else
            FillPlanes = scfg.VFlip ? FLSWFillPlanesFlip : FLSWFillPlanes;

        return ret;
    }
    bool FLSWYUVConfig(AVPixelFormat format)
    {
        if (scfg.ColorRange == ColorRange.Limited)
            defines.Add(dYUVLimited);
        else
        {
            psId += "f";
            defines.Add(dYUVFull);
        }

        if (scfg.ColorSpace == ColorSpace.BT709)
            psData.CoeffsIndex = 1;
        else if (scfg.ColorSpace == ColorSpace.BT2020)
            psData.CoeffsIndex = 0;
        else
            psData.CoeffsIndex = 2;

        if (scfg.PixelPlanes == 1 && format is
            AVPixelFormat.Y210le or
            AVPixelFormat.Y212le or
            AVPixelFormat.Y216le or
            AVPixelFormat.Yuyv422 or
            AVPixelFormat.Yvyu422 or
            AVPixelFormat.Uyvy422)
        {
            bool oddWidth   = (scfg.txtWidth & 1) != 0;
            bool nativeYuy2 = VideoProcessor == VideoProcessors.D3D11 && scfg.PixelFormat == AVPixelFormat.Yuyv422;
            if (nativeYuy2 && oddWidth)
                return false; // Native DXGI YUY2 requires an even surface width.

            psCase  = PSCase.YUVPacked;
            psId   += ((int)psCase).ToString();
            if (oddWidth)
            {
                defines.Add(dOddPackedWidth);
                psId += "o";
            }

            // The shader reads one four-component texel per pair of luma samples.
            uint pairs = ChromaPlaneSize(scfg.txtWidth, 1);
            psData.UVOffset     = 1.0f / pairs;
            txtDesc[0].Width    = nativeYuy2 ? scfg.txtWidth : pairs;
            txtDesc[0].Height   = scfg.txtHeight;

            if (scfg.PixelComp0Depth > 8)
            {
                psId += "x";
                defines.Add(dYUV16);
                txtDesc[0].Format = srvDesc[0].Format = Format.R16G16B16A16_UNorm;
            }
            else
            {
                txtDesc[0].Format   = nativeYuy2 ? Format.YUY2 : Format.R8G8B8A8_UNorm;
                srvDesc[0].Format   = Format.R8G8B8A8_UNorm;
            }

            string header = @"
float  texX = input.Texture.x;
float  lumaX = videoUV.x;
#if defined(dOddPackedWidth)
texX *= Config.chromaScale.x;
lumaX *= Config.chromaScale.x;
#endif
float  halfLumaTexel = Config.uvOffset * 0.25;
#if defined(dOddPackedWidth)
lumaX = clamp(lumaX, halfLumaTexel, Config.chromaScale.x - halfLumaTexel);
#endif
float  posx = lumaX - halfLumaTexel;
float  fx = frac(posx / Config.uvOffset);
float  pos1 = posx + ((0.5 - fx) * Config.uvOffset);
float  pos2 = posx + ((1.5 - fx) * Config.uvOffset);

float4 c1 = Texture1.Sample(Sampler, float2(pos1, videoUV.y));
float4 c2 = Texture1.Sample(Sampler, float2(pos2, videoUV.y));
float4 sitedChroma = lerp(c1, c2, fx);
if (Config.chromaOffset.x != 0.0)
    sitedChroma = Texture1.Sample(Sampler, float2(texX + halfLumaTexel + Config.chromaOffset.x, videoUV.y));
";
            if (format is
                AVPixelFormat.Yuyv422 or
                AVPixelFormat.Y210le or
                AVPixelFormat.Y212le or
                AVPixelFormat.Y216le)
            {
                psId += "a";

                SetPS(header + @"
float  leftY    = lerp(c1.r, c1.b, fx * 2);
float  rightY   = lerp(c1.b, c2.r, fx * 2 - 1);
float2 outUV    = sitedChroma.ga;
float  outY     = lerp(leftY, rightY, step(0.5, fx));
color = float4(outY, outUV, 1.0f);
", defines);
            }
            else if (format == AVPixelFormat.Yvyu422)
            {
                psId += "b";

                SetPS(header + @"
float  leftY    = lerp(c1.r, c1.b, fx * 2);
float  rightY   = lerp(c1.b, c2.r, fx * 2 - 1);
float2 outUV    = sitedChroma.ag;
float  outY     = lerp(leftY, rightY, step(0.5, fx));
color = float4(outY, outUV, 1.0f);
", defines);
            }
            else // UYVY
            {
                psId += "c";

                SetPS(header + @"
float  leftY    = lerp(c1.g, c1.a, fx * 2);
float  rightY   = lerp(c1.a, c2.g, fx * 2 - 1);
float2 outUV    = sitedChroma.rb;
float  outY     = lerp(leftY, rightY, step(0.5, fx));
color = float4(outY, outUV, 1.0f);
", defines);
            }
        }

        // Y_UV | nv12,nv21,nv24,nv42,p010le,p016le,p410le,p416le | (log2_chroma_w != log2_chroma_h / Interleaved) (? nv16,nv20le,p210le,p216le)
        // This covers all planes == 2 YUV (Semi-Planar)
        else if (scfg.PixelPlanes == 2) // No Alpha
        {
            psCase  = PSCase.YUVSemiPlanar;
            psId   += ((int)psCase).ToString();

            txtDesc[0].Width    = scfg.txtWidth;
            txtDesc[0].Height   = scfg.txtHeight;
            txtDesc[1].Width    = ChromaPlaneSize(scfg.txtWidth, scfg.PixelFormatDesc->log2_chroma_w);
            txtDesc[1].Height   = ChromaPlaneSize(scfg.txtHeight, scfg.PixelFormatDesc->log2_chroma_h);

            var components = av_pix_fmt_desc_get(format)->comp;
            string offsets = components[1].offset > components[2].offset ? "gr" : "rg";
            psId += offsets;

            if (scfg.PixelComp0Depth > 8)
            {
                psId += "x";
                defines.Add(dYUV16);
                txtDesc[0].Format = srvDesc[0].Format = Format.R16_UNorm;
                txtDesc[1].Format = srvDesc[1].Format = Format.R16G16_UNorm;
            }
            else
            {
                txtDesc[0].Format = srvDesc[0].Format = Format.R8_UNorm;
                txtDesc[1].Format = srvDesc[1].Format = Format.R8G8_UNorm;
            }

            switch (splitFrameAlphaPosition)
            {
                case SplitFrameAlphaPosition.None:
                    SetPS(@"
color = float4(
SampleVideo(Texture1, input.Texture, videoUV).r,
SampleVideoChroma(Texture2, input.Texture)." + offsets + @",
1.0);
", defines);
                    break;
                case SplitFrameAlphaPosition.Left:
                    psId += "l";
                    SetPS(@"
color.rgb = float3(
Texture1.Sample(Sampler, float2(0.5 + (videoUV.x / 2), videoUV.y)).r,
SampleSplitChroma(Texture2, float2(0.5 + (input.Texture.x / 2), input.Texture.y), float2(0.5, 0), float2(1, 1))." + offsets +
SampleSplitFrameAlpha("videoUV.x / 2", "videoUV.y"), defines);
                    break;
                case SplitFrameAlphaPosition.Right:
                    psId += "r";
                    SetPS(@"
color.rgb = float3(
Texture1.Sample(Sampler, float2(videoUV.x / 2, videoUV.y)).r,
SampleSplitChroma(Texture2, float2(input.Texture.x / 2, input.Texture.y), float2(0, 0), float2(0.5, 1))." + offsets +
SampleSplitFrameAlpha("0.5 + (videoUV.x / 2)", "videoUV.y"), defines);
                    break;
                case SplitFrameAlphaPosition.Top:
                    psId += "t";
                    SetPS(@"
color.rgb = float3(
Texture1.Sample(Sampler, float2(videoUV.x, 0.5 + (videoUV.y / 2))).r,
SampleSplitChroma(Texture2, float2(input.Texture.x, 0.5 + (input.Texture.y / 2)), float2(0, 0.5), float2(1, 1))." + offsets +
SampleSplitFrameAlpha("videoUV.x", "videoUV.y / 2"), defines);
                    break;
                case SplitFrameAlphaPosition.Bottom:
                    psId += "b";
                    SetPS(@"
color.rgb = float3(
Texture1.Sample(Sampler, float2(videoUV.x, videoUV.y / 2)).r,
SampleSplitChroma(Texture2, float2(input.Texture.x, input.Texture.y / 2), float2(0, 0), float2(1, 0.5))." + offsets +
SampleSplitFrameAlpha("videoUV.x", "0.5 + (videoUV.y / 2)"), defines);
                    break;
            }

        }

        // Y_U_V
        else if (scfg.PixelPlanes > 2) // Possible Alpha
        {
            psCase  = PSCase.YUVPlanar;
            psId   += ((int)psCase).ToString();

            txtDesc[0].Width    = txtDesc[3].Width = scfg.txtWidth;
            txtDesc[0].Height   = txtDesc[3].Height= scfg.txtHeight;
            txtDesc[1].Width    = txtDesc[2].Width = ChromaPlaneSize(scfg.txtWidth, scfg.PixelFormatDesc->log2_chroma_w);
            txtDesc[1].Height   = txtDesc[2].Height = ChromaPlaneSize(scfg.txtHeight, scfg.PixelFormatDesc->log2_chroma_h);

            string shader = @"
color.r = SampleVideo(Texture1, input.Texture, videoUV).r;
color.g = SampleVideoChroma(Texture2, input.Texture).r;
color.b = SampleVideoChroma(Texture3, input.Texture).r;
";
            // TODO: eg. Gamma28 => color.r = pow(color.r, 2.8); and then it needs back after yuv->rgb with c = pow(c, 1.0 / 2.8);

            if (scfg.PixelPlanes == 4)
            {
                psId += "x";

                shader += @"
color.a = SampleVideo(Texture4, input.Texture, videoUV).r;
";
            }

            Format  curFormat = Format.R8_UNorm;
            int     maxBits   = 8;
            if (scfg.PixelComp0Depth > 8)
            {
                psId += "a";
                defines.Add(dYUV16);
                curFormat = Format.R16_UNorm;
                maxBits = 16;
            }

            for (int i = 0; i < scfg.PixelPlanes; i++)
                txtDesc[i].Format = srvDesc[i].Format = curFormat;

            // TBR: This is an estimation from N-bits to eg 16-bits (should include alpha!?)
            if (maxBits - scfg.PixelComp0Depth != 0)
            {
                psId += scfg.PixelComp0Depth;
                shader += @"
color *= pow(2, " + (maxBits - scfg.PixelComp0Depth) + @");
";
            }

            if (scfg.PixelPlanes < 4)
                switch (splitFrameAlphaPosition)
                {
                    case SplitFrameAlphaPosition.None:
                        shader += @"
color.a = 1.0f;
";
                        break;
                    case SplitFrameAlphaPosition.Left:
                        psId += "l";
                        shader = @"
float2 uv = float2(0.5 + (input.Texture.x / 2), input.Texture.y);
color.r = Texture1.Sample(Sampler, float2(0.5 + (videoUV.x / 2), videoUV.y)).r;
color.g = SampleSplitChroma(Texture2, uv, float2(0.5, 0), float2(1, 1)).r;
color.b = SampleSplitChroma(Texture3, uv, float2(0.5, 0), float2(1, 1)).r;" +
SampleSplitFrameAlpha("videoUV.x / 2", "videoUV.y");

                        break;
                    case SplitFrameAlphaPosition.Right:
                        psId += "r";
                        shader = @"
float2 uv = float2(input.Texture.x / 2, input.Texture.y);
color.r = Texture1.Sample(Sampler, float2(videoUV.x / 2, videoUV.y)).r;
color.g = SampleSplitChroma(Texture2, uv, float2(0, 0), float2(0.5, 1)).r;
color.b = SampleSplitChroma(Texture3, uv, float2(0, 0), float2(0.5, 1)).r;" +
SampleSplitFrameAlpha("0.5 + (videoUV.x / 2)", "videoUV.y");

                        break;
                    case SplitFrameAlphaPosition.Top:
                        psId += "t";
                        shader = @"
float2 uv = float2(input.Texture.x, 0.5 + (input.Texture.y / 2));
color.r = Texture1.Sample(Sampler, float2(videoUV.x, 0.5 + (videoUV.y / 2))).r;
color.g = SampleSplitChroma(Texture2, uv, float2(0, 0.5), float2(1, 1)).r;
color.b = SampleSplitChroma(Texture3, uv, float2(0, 0.5), float2(1, 1)).r;" +
SampleSplitFrameAlpha("videoUV.x", "videoUV.y / 2");

                        break;
                    case SplitFrameAlphaPosition.Bottom:
                        psId += "b";
                        shader = @"
float2 uv = float2(input.Texture.x, input.Texture.y / 2);
color.r = Texture1.Sample(Sampler, float2(videoUV.x, videoUV.y / 2)).r;
color.g = SampleSplitChroma(Texture2, uv, float2(0, 0), float2(1, 0.5)).r;
color.b = SampleSplitChroma(Texture3, uv, float2(0, 0), float2(1, 0.5)).r;" +
SampleSplitFrameAlpha("videoUV.x", "0.5 + (videoUV.y / 2)");

                        break;
                }

            SetPS(shader, defines);
        }

        return true;
    }
    bool FLSWRGBConfig(AVPixelFormat format)
    {
        // RGB/BGR 24/48-bit input is expanded to four-component texels during upload.
        if (scfg.PixelPlanes == 1 && ( // Possible Alpha
            format is
            AVPixelFormat.RGB24 or
            AVPixelFormat.BGR24 or
            AVPixelFormat.RGB48LE or
            AVPixelFormat.BGR48LE or
            AVPixelFormat._0RGB or
            AVPixelFormat.RGB0 or
            AVPixelFormat._0BGR or
            AVPixelFormat.BGR0 or
            AVPixelFormat.ARGB or
            AVPixelFormat.RGBA or
            AVPixelFormat.ABGR or
            AVPixelFormat.BGRA or
            AVPixelFormat.RGBA64LE or
            AVPixelFormat.BGRA64LE or
            AVPixelFormat.RGBAF16LE or
            AVPixelFormat.RGBAF32LE))
        {
            psCase  = PSCase.RGBPacked;
            psId   += ((int)psCase).ToString();

            txtDesc[0].Width   = scfg.txtWidth;
            txtDesc[0].Height  = scfg.txtHeight;

            txtDesc[0].Format = srvDesc[0].Format = format switch
            {
                AVPixelFormat.RGBAF16LE => Format.R16G16B16A16_Float,
                AVPixelFormat.RGBAF32LE => Format.R32G32B32A32_Float,
                _ => scfg.PixelComp0Depth > 8 ? Format.R16G16B16A16_UNorm : Format.R8G8B8A8_UNorm
            };
            if (scfg.PixelComp0Depth > 8)
                psId += "1";

            string offsets = "";
            var layout = av_pix_fmt_desc_get(format);
            int componentCount = layout->nb_components;
            for (int i = 0; i < componentCount; i++)
                offsets += pixelOffsets[layout->comp[i].offset / ((scfg.PixelComp0Depth + 7) / 8)];

            psId += offsets;

            string shader;
            if (componentCount == 4)
            {
                var order = string.Join(", ", offsets.Select(component => "rgba".IndexOf(component)));
                shader = @$"
color = SampleRgba(input.Texture, videoUV, int4({order}), false);
";
            }
            else
                shader = @$"
color = float4(SampleRgb(Texture1, input.Texture, videoUV).{offsets}, 1.0f);
";
            // TODO: Should transfer it to pixel shader
            if (scfg.ColorRange == ColorRange.Limited)
            {   // RGBLimitedToFull
                psId += "k";
                shader += @"
color.rgb = (color.rgb - rgbOffset) * rgbScale;
";
            }

            SetPS(shader, defines);
        }

        else if (scfg.PixelPlanes == 1)
        {
            var packedFormat = format switch
            {
                AVPixelFormat.RGB444LE or AVPixelFormat.BGR444LE => Format.B4G4R4A4_UNorm,
                AVPixelFormat.RGB555LE or AVPixelFormat.BGR555LE => Format.B5G5R5A1_UNorm,
                AVPixelFormat.RGB565LE or AVPixelFormat.BGR565LE => Format.B5G6R5_UNorm,
                AVPixelFormat.X2RGB10LE or AVPixelFormat.X2BGR10LE => Format.R10G10B10A2_UNorm,
                _ => Format.Unknown
            };
            const FormatSupport required = FormatSupport.Texture2D | FormatSupport.ShaderSample;
            if (packedFormat == Format.Unknown || (device.CheckFormatSupport(packedFormat) & required) != required)
                return false;

            psCase  = PSCase.RGBPacked2;
            psId   += ((int)psCase).ToString();
            string offsets = format is AVPixelFormat.BGR444LE or AVPixelFormat.BGR555LE or AVPixelFormat.BGR565LE or AVPixelFormat.X2RGB10LE
                ? "bgr" : "rgb";
            psId += offsets;

            txtDesc[0].Width    = scfg.txtWidth;
            txtDesc[0].Height   = scfg.txtHeight;
            // Some devices allow sampling this format without supporting it as a render target.
            txtDesc[0].BindFlags = BindFlags.ShaderResource;
            txtDesc[0].Format   = srvDesc[0].Format = packedFormat;

            string shader = $@"
color = float4(SampleRgb(Texture1, input.Texture, videoUV).{offsets}, 1.0f);
";
            if (scfg.ColorRange == ColorRange.Limited)
            {   // RGBLimitedToFull
                bool tenBit = packedFormat == Format.R10G10B10A2_UNorm;
                psId += tenBit ? "k10" : "k";
                // Limited-range 10-bit RGB uses codes 64 through 940.
                shader += tenBit ? "color.rgb = (color.rgb - 64.0 / 1023.0) * (1023.0 / 876.0);" :
                    "color.rgb = (color.rgb - rgbOffset) * rgbScale;";
            }

            SetPS(shader, defines);
        }

        // GBR(A)
        else if (scfg.PixelPlanes > 2) // Possible Alpha | TBR: Usually transfer func 'Linear' for > 8-bit which requires pow (*?)
        {
            bool isFloat = scfg.PixelFormatDesc->flags.HasFlag(PixFmtFlags.Float);
            int depth = scfg.PixelComp0Depth;
            if (isFloat ? depth is not (16 or 32) : depth > 16)
                return false;

            psCase  = PSCase.RGBPlanar;
            psId   += ((int)psCase).ToString();

            for (int i = 0; i < scfg.PixelPlanes; i++)
            {
                txtDesc[i].Width    = scfg.txtWidth;
                txtDesc[i].Height   = scfg.txtHeight;
            }

            string shader = @"
color.g = SampleRgb(Texture1, input.Texture, videoUV).r;
color.b = SampleRgb(Texture2, input.Texture, videoUV).r;
color.r = SampleRgb(Texture3, input.Texture, videoUV).r;
";
            if (scfg.PixelPlanes == 4)
            {
                psId += "x";

                shader = @"
color = SampleRgba(input.Texture, videoUV, int4(0, 1, 2, 3), true);
";
            }

            /* TODO:
                * Using pow for scale/normalize is not accurate (when maxBits != scfg.PixelComp0Depth)
                * Mainly affects gbrp10 (should prefer Texture2D<float> for more accurate and better performance)
                */

            Format  curFormat = Format.R8_UNorm;
            int     maxBits   = 8;
            if (isFloat)
            {
                psId += "F";
                curFormat   = depth == 16 ? Format.R16_Float : Format.R32_Float;
                maxBits     = depth;
            }
            else if (depth > 8)
            {
                psId += "b";
                curFormat   = Format.R16_UNorm;
                maxBits     = 16;
            }

            for (int i = 0; i < scfg.PixelPlanes; i++)
                txtDesc[i].Format = srvDesc[i].Format = curFormat;

            if (maxBits != depth)
            {
                psId += depth;
                shader += @"
color *= pow(2, " + (maxBits - depth) + @");
";
            }

            // TODO: Should transfer it to pixel shader
            if (scfg.ColorRange == ColorRange.Limited)
            {   // RGBLimitedToFull
                psId += "k";
                shader += @"
color.rgb = (color.rgb - rgbOffset) * rgbScale;
";
            }

            if (scfg.PixelPlanes < 4)
                shader += @"
color.a = 1.0f;
";
            SetPS(shader, defines);
        }

        return true;
    }
    bool FLSWGrayConfig()
    {
        var desc = scfg.PixelFormatDesc;
        int depth = scfg.PixelComp0Depth;
        bool isFloat = desc->flags.HasFlag(PixFmtFlags.Float);
        if (scfg.PixelPlanes != 1 || desc->flags.HasFlag(PixFmtFlags.Bitstream) ||
            (isFloat ? depth is not (16 or 32) : depth is < 8 or > 16))
            return false;

        bool alpha = desc->nb_components == 2;
        psCase  = PSCase.Gray;
        psId   += ((int)psCase).ToString();
        if (alpha)
            psId += "A";

        txtDesc[0].Width    = scfg.txtWidth;
        txtDesc[0].Height   = scfg.txtHeight;

        string shader = alpha ? @"
color = SampleRgba(input.Texture, videoUV, int4(0, 0, 0, 1), false);
" : @"
color = float4(SampleVideo(Texture1, input.Texture, videoUV).rrr, 1.0f);
";
        int maxBits = 8;
        if (isFloat)
        {
            psId += "F";
            maxBits = depth;
            txtDesc[0].Format = srvDesc[0].Format = depth == 16
                ? (alpha ? Format.R16G16_Float : Format.R16_Float)
                : (alpha ? Format.R32G32_Float : Format.R32_Float);
        }
        else if (depth > 8)
        {
            psId += "x";
            maxBits = 16;
            txtDesc[0].Format = srvDesc[0].Format = alpha ? Format.R16G16_UNorm : Format.R16_UNorm;
        }
        else
            txtDesc[0].Format = srvDesc[0].Format = alpha ? Format.R8G8_UNorm : Format.R8_UNorm;

        if (maxBits != depth)
        {
            psId += depth;
            shader += @"
color.rgb *= pow(2, " + (maxBits - depth) + @");
";
        }

        // TODO: Should transfer it to pixel shader
        if (scfg.ColorRange == ColorRange.Limited)
        {   // RGBLimitedToFull
            psId += "k";
            shader += alpha && !isFloat && depth == 16
                ? "color.rgb = (color.rgb * (257.0 / 256.0) - rgbOffset) * rgbScale;"
                : "color.rgb = (color.rgb - rgbOffset) * rgbScale;";
        }

        SetPS(shader, defines);

        return true;
    }

    static string SampleSplitFrameAlpha(string x, string y) => $@"
#if defined(dYUVLimited)
color.a = YUVToRGBLimited(float3(Texture1.Sample(Sampler, float2({x}, {y})).r, float2(0.5, 0.5))).r;
#else
color.a = YUVToRGBFull(float3(Texture1.Sample(Sampler, float2({x}, {y})).r, float2(0.5, 0.5))).r;
#endif
";

    void FLConfigureChromaSiting(PSCase layout, ref PSBufferType data)
    {
        data.ChromaOffset = Vector2.Zero;
        data.ChromaScale = data.ChromaMax = data.ChromaTexel = Vector2.One;
        data.ChromaMin = Vector2.Zero;
        data.ChromaField = Vector4.Zero;
        int x = 128, y = 128;
        bool known = av_chroma_location_enum_to_pos(&x, &y, scfg.ChromaLocation) == 0;

        if (layout == PSCase.YUVPacked)
        {
            // Map the visible luma width into the full packed pairs, including the padded pair for odd widths.
            float packedWidth = 2.0f * txtDesc[0].Width;
            data.ChromaScale.X = scfg.txtWidth / packedWidth;
            if (known)
                data.ChromaOffset.X = -x / (256.0f * packedWidth);
            return;
        }

        if (layout is not (PSCase.HW or PSCase.YUVSemiPlanar or PSCase.YUVPlanar))
            return;

        int shiftX = scfg.PixelFormatDesc->log2_chroma_w;
        int shiftY = scfg.PixelFormatDesc->log2_chroma_h;
        uint stepX = 1u << shiftX, stepY = 1u << shiftY;
        uint chromaWidth = ChromaPlaneSize(scfg.txtWidth, shiftX);
        uint chromaHeight = ChromaPlaneSize(scfg.txtHeight, shiftY);
        var texel = new Vector2(1.0f / chromaWidth, 1.0f / chromaHeight);
        var extent = new Vector2(stepX * (float)chromaWidth, stepY * (float)chromaHeight);
        var scale = new Vector2(scfg.txtWidth, scfg.txtHeight) / extent;
        var offset = new Vector2(known ? (stepX - 1) * (128 - x) / 256.0f : 0,
                                 known && scfg.FieldOrder == VideoFrameFormat.Progressive ? (stepY - 1) * (128 - y) / 256.0f : 0) / extent;
        var source = scfg.Crop;
        var first = new Vector2(source.Left / stepX, source.Top / stepY);
        var last = new Vector2(ChromaPlaneSize(scfg.txtWidth - source.Right, shiftX),
                               ChromaPlaneSize(scfg.txtHeight - source.Bottom, shiftY));

        if (scfg.VFlip)
        {
            offset.Y = 1 - scale.Y - offset.Y;
            (first.Y, last.Y) = (chromaHeight - last.Y, chromaHeight - first.Y);
        }

        data.ChromaScale = scale;
        data.ChromaOffset = offset;
        data.ChromaTexel = texel;
        data.ChromaMin = (first + new Vector2(0.5f)) * texel;
        data.ChromaMax = Vector2.Max(data.ChromaMin, (last - new Vector2(0.5f)) * texel);
        data.ChromaField = new(scfg.txtHeight, stepY, (stepY - 1) * (known ? y / 256.0f : 0.5f), scfg.VFlip ? 1 : 0);
    }

    static uint ChromaPlaneSize(uint lumaSize, int shift) => (lumaSize + ((1u << shift) - 1)) >> shift;

    VideoFrame FLHWFillPlanes(ref AVFrame* frame)
    {
        if (frame->data[0] != ffTexture.NativePointer)
        {
            Log.Error($"[V] Frame Dropped (Invalid HW Texture Pointer)");
            av_frame_unref(frame);
            return null;
        }

        srvDesc[0].Texture2DArray.FirstArraySlice = srvDesc[1].Texture2DArray.FirstArraySlice = (uint)frame->data[1];

        VideoFrame mFrame = new()
        {
            AVFrame     = frame,
            Timestamp   = (long)(frame->pts * scfg.Timebase) - VideoDecoder.Demuxer.StartTime,
            SRV         = [
                device.CreateShaderResourceView(ffTexture, srvDesc[0]),
                device.CreateShaderResourceView(ffTexture, srvDesc[1])],
        };

        if (isDovi)
            (mFrame.Dovi, mFrame.DoviL1Nits) = FLDoviPrepare(frame);

        frame = av_frame_alloc();
        return mFrame;
    }
    VideoFrame FLSWNewFrame(AVFrame* frame)
    {
        VideoFrame mFrame = new()
        {
            Timestamp   = (long)(frame->pts * scfg.Timebase) - VideoDecoder.Demuxer.StartTime,
            Texture     = new ID3D11Texture2D            [scfg.PixelPlanes],
            SRV         = new ID3D11ShaderResourceView   [scfg.PixelPlanes]
        };

        if (isDovi)
            (mFrame.Dovi, mFrame.DoviL1Nits) = FLDoviPrepare(frame);

        return mFrame;
    }

    VideoFrame FLSWFillPlanes(ref AVFrame* frame)
    {
        var mFrame = FLSWNewFrame(frame);
        for (int i = 0; i < scfg.PixelPlanes; i++)
        {
            subData[0].RowPitch     = (uint)frame->linesize[i];
            subData[0].DataPointer  = frame->data[i];

            if (subData[0].RowPitch < txtDesc[i].Width)
            {   // Prevent reading more than the actual data (Access Violation #424)
                av_frame_unref(frame);
                mFrame.Dispose();
                return null;
            }

            mFrame.Texture[i]  = device.CreateTexture2D         (txtDesc[i],        subData);
            mFrame.SRV[i]      = device.CreateShaderResourceView(mFrame.Texture[i], srvDesc[i]);
        }

        av_frame_unref(frame);
        return mFrame;
    }
    VideoFrame FLSWFillPlanesFlip(ref AVFrame* frame)
    {   // Negative linesize needs vertical flipping | [Bottom -> Top] data[i] points to last row and we need to move at first (height - 1) rows
        var mFrame = FLSWNewFrame(frame);
        for (int i = 0; i < scfg.PixelPlanes; i++)
        {
            int stride = frame->linesize[i];

            subData[0].RowPitch     = (uint)Math.Abs(stride);
            subData[0].DataPointer  = stride < 0 ? frame->data[i] + stride * ((int)txtDesc[i].Height - 1) : frame->data[i];

            if (subData[0].RowPitch < txtDesc[i].Width)
            {   // Prevent reading more than the actual data (Access Violation #424)
                av_frame_unref(frame);
                mFrame.Dispose();
                return null;
            }

            mFrame.Texture[i]  = device.CreateTexture2D         (txtDesc[i],        subData);
            mFrame.SRV[i]      = device.CreateShaderResourceView(mFrame.Texture[i], srvDesc[i]);
        }

        av_frame_unref(frame);
        return mFrame;
    }

    int FLSWConvertedPitch(int sourcePitch) => flUploadConversion switch
    {
        SWUploadConversion.RGB24 or SWUploadConversion.RGB48 or SWUploadConversion.RGB48Swap16 => sourcePitch / 3 * 4,
        _ => sourcePitch
    };

    VideoFrame FLSWFillPlanesConverted(ref AVFrame* frame)
    {
        var mFrame = FLSWNewFrame(frame);
        bool uploaded = false;
        try
        {
            fixed (byte* buffer = flUploadBuffer)
                for (int i = 0; i < scfg.PixelPlanes; i++)
                {
                    int sourcePitch = flUploadSourcePitch[i];
                    int targetPitch = FLSWConvertedPitch(sourcePitch);
                    int stride = frame->linesize[i];
                    int pitch = Math.Abs(stride);
                    byte* source = (byte*)frame->data[i];
                    if (source == null || pitch < sourcePitch)
                        return null;

                    int height = (int)txtDesc[i].Height;
                    // Keep the memory orientation expected by the renderer's vertical flip.
                    if (stride < 0)
                        source += (nint)stride * (height - 1);

                    if (pitch == sourcePitch && sourcePitch == targetPitch)
                    {
                        int size = targetPitch * height;
                        FLSWConvertRow(new(source, size), new(buffer, size));
                    }
                    else
                    {
                        byte* target = buffer;
                        for (int y = 0; y < height; y++, source += pitch, target += targetPitch)
                            FLSWConvertRow(new(source, sourcePitch), new(target, targetPitch));
                    }

                    subData[0].RowPitch = (uint)targetPitch;
                    subData[0].DataPointer = (nint)buffer;
                    mFrame.Texture[i] = device.CreateTexture2D(txtDesc[i], subData);
                    mFrame.SRV[i] = device.CreateShaderResourceView(mFrame.Texture[i], srvDesc[i]);
                }

            uploaded = true;
            return mFrame;
        }
        finally
        {
            av_frame_unref(frame);
            if (!uploaded)
                mFrame.Dispose();
        }
    }

    void FLSWConvertRow(ReadOnlySpan<byte> source, Span<byte> target)
    {
        switch (flUploadConversion)
        {
            case SWUploadConversion.Swap16:
                BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<byte, ushort>(source), MemoryMarshal.Cast<byte, ushort>(target));
                break;
            case SWUploadConversion.Swap32:
                BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<byte, uint>(source), MemoryMarshal.Cast<byte, uint>(target));
                break;
            case SWUploadConversion.RGB24:
            {
                var pixels = MemoryMarshal.Cast<byte, uint>(target);
                for (int i = 0, j = 0; i < pixels.Length; i++, j += 3)
                    pixels[i] = 0xFF000000u | (uint)source[j] | ((uint)source[j + 1] << 8) | ((uint)source[j + 2] << 16);
                break;
            }
            case SWUploadConversion.RGB48:
            case SWUploadConversion.RGB48Swap16:
            {
                var words = MemoryMarshal.Cast<byte, ushort>(source);
                var pixels = MemoryMarshal.Cast<byte, ulong>(target);
                for (int i = 0, j = 0; i < pixels.Length; i++, j += 3)
                    pixels[i] = 0xFFFF000000000000ul | words[j] | ((ulong)words[j + 1] << 16) | ((ulong)words[j + 2] << 32);

                if (flUploadConversion == SWUploadConversion.RGB48Swap16)
                {
                    var targetWords = MemoryMarshal.Cast<byte, ushort>(target);
                    BinaryPrimitives.ReverseEndianness(targetWords, targetWords);
                }
                break;
            }
        }
    }

    // EL SRVs are lazy: the decoded EL arrives after the BL is cached.
    // Called under the render/device lock; the AVFrame owns the surface.
    bool FLBindFEL(VideoFrame frame)
    {
        bool ready = false;

        if (frame.Dovi is { HasFEL: true } dovi && frame.AVFrame != null &&
            frame.AVFrameFEL != null && ffTextureFEL != null &&
            frame.AVFrameFEL->data[0] == ffTextureFEL.NativePointer &&
            frame.AVFrameFEL->width > 0 && frame.AVFrameFEL->height > 0 &&
            frame.AVFrame->width > 0 && frame.AVFrame->height > 0)
        {
            // The surface format determines the normalized -> integer-code scale.
            // Unsupported layouts deliberately fall back to BL-only reconstruction.
            float scale = ffTextureDescFEL.Format switch
            {
                Format.P010 when dovi.ELBitDepth == 10 => 65535.0f / 64.0f,
                Format.P016 when dovi.ELBitDepth == 16 => 65535.0f,
                Format.NV12 when dovi.ELBitDepth == 8  => 255.0f,
                _ => 0.0f
            };

            if (scale > 0.0f && ffTextureDescFEL.Width > 0 && ffTextureDescFEL.Height > 0 &&
                ffTextureDesc.Width > 0 && ffTextureDesc.Height > 0)
            {
                if (frame.SRVFEL == null)
                {
                    uint slice = (uint)frame.AVFrameFEL->data[1];
                    if (slice >= ffTextureDescFEL.ArraySize)
                    {
                        Log.Warn("Invalid EL decoder surface index");
                    }
                    else
                    {
                        var descY = srvDesc[0];
                        var descUV = srvDesc[1];
                        descY.Format = dovi.ELBitDepth > 8 ? Format.R16_UNorm : Format.R8_UNorm;
                        descUV.Format = dovi.ELBitDepth > 8 ? Format.R16G16_UNorm : Format.R8G8_UNorm;
                        descY.Texture2DArray.FirstArraySlice = slice;
                        descUV.Texture2DArray.FirstArraySlice = slice;

                        // No partially created SRV pair escapes on failure.
                        ID3D11ShaderResourceView y = null;
                        try
                        {
                            y = device.CreateShaderResourceView(ffTextureFEL, descY);
                            var uv = device.CreateShaderResourceView(ffTextureFEL, descUV);
                            frame.SRVFEL = [y, uv];
                        }
                        catch (Exception ex)
                        {
                            y?.Dispose();
                            Log.Warn($"Failed to create EL SRVs ({ex.Message})");
                        }
                    }
                }

                if (frame.SRVFEL != null)
                {
                    felInfo = new(1.0f, scale,
                        ffTextureDesc.Width * (float)frame.AVFrameFEL->width /
                            (frame.AVFrame->width * (float)ffTextureDescFEL.Width),
                        ffTextureDesc.Height * (float)frame.AVFrameFEL->height /
                            (frame.AVFrame->height * (float)ffTextureDescFEL.Height));
                    context.PSSetShaderResources(2, frame.SRVFEL);
                    ready = true;
                }
            }
        }

        if (!ready)
        {
            // A previous frame may have bound t2/t3. Never sample stale EL.
            context.PSSetShaderResource(2, null);
            context.PSSetShaderResource(3, null);
        }

        return ready;
    }

    void SetPS(ReadOnlySpan<char> sampleHLSL, List<string> defines = null)
    {
        // Already set with PSSetShader
        if (VideoProcessor == VideoProcessors.D3D11 || psId == psIdPrev)
            return;

        // Check local cache (TBR: might up limit?)
        if (!psShader.TryGetValue(psId, out var shader))
        {   // Check global/static cache for Blob
            shader = ShaderCompiler.CompilePS(device, psId, sampleHLSL, defines);
            psShader[psId] = shader;
        }

        // Save CurShader so we can set it back again if we switch temporary?*
        context.PSSetShader(shader);
        psIdPrev = psId;

        FLHDRSetPS(sampleHLSL, defines);
    }
}

enum PSCase : int
{
    None,
    HW,
    HWD3,
    SWD3,
        
    Gray,
    RGBPacked,
    RGBPacked2,
    RGBPlanar,

    YUVPacked,
    YUVSemiPlanar,
    YUVPlanar,
    SwsScale
}
