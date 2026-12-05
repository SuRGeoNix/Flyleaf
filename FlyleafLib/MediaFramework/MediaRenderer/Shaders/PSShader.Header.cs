namespace FlyleafLib.MediaFramework.MediaRenderer;

internal static partial class ShaderCompiler
{
    static ReadOnlySpan<byte> PS_HEADER => @"
#pragma warning( disable: 3571 )

Texture2D		Texture1		: register(t0);
Texture2D		Texture2		: register(t1);
Texture2D		Texture3		: register(t2);
Texture2D		Texture4		: register(t3);
SamplerState    Sampler         : register(s0);

struct ConfigData
{
    int coefsIndex;

    float brightness;
    float contrast;
    float hue;
    float saturation;

    float uvOffset;
    float2 chromaOffset;
    float2 chromaScale;
    float2 chromaMin;
    float2 chromaMax;
    float2 chromaTexel;
    float4 chromaField;
    float4 packScale;
    float4 videoBounds;
};

cbuffer Config : register(b0)
{
    ConfigData Config;
};

inline float2 ChromaUV(float2 uv)
{
    float2 pos = uv * Config.chromaScale + Config.chromaOffset;
#if defined(dPanoWrap) && !defined(dHDRDetect)
    return float2(pos.x, clamp(pos.y, Config.chromaMin.y, Config.chromaMax.y));
#else
    return clamp(pos, Config.chromaMin, Config.chromaMax);
#endif
}

#if defined(dYUVLimited)
static const float3x3 coefs[3] =
{
    {	// 0: BT.2020 (Limited)
        1.16438356,  0.00000000,  1.67867410,
        1.16438356, -0.18732601, -0.65042418,
        1.16438356,  2.14177196,  0.00000000
    },
    {	// 1: BT.709  (Limited)
        1.16438356,  0.00000000,  1.79274107,
        1.16438356, -0.21324861, -0.53290933,
        1.16438356,  2.11240179,  0.00000000
    },
    {	// 2: BT.601  (Limited)
        1.16438356,  0.00000000,  1.59602678,
        1.16438356, -0.39176160, -0.81296823,
        1.16438356,  2.01723214,  0.00000000
    }
};

inline float3 YUVToRGBLimited(float3 yuv)
{
    #if defined(dYUV16)
        // P010 limited, sampled as R16_UNorm. Convert 10-bit MSB-aligned UNorm to the equivalent 8-bit-normalized code domain.
        yuv *= 257.0 / 256.0;
    #endif
    
    yuv.x  -= 16.0 / 255.0;
    yuv.yz -= 128.0 / 255.0;

    return mul(coefs[Config.coefsIndex], yuv);
}
#elif defined(dYUVFull)
static const float3x3 coefs[3] =
{
    {	// 0: BT.2020 (Full)
        1.00000000,  0.00000000,  1.47460000,
        1.00000000, -0.16455313, -0.57135313,
        1.00000000,  1.88140000,  0.00000000
    },
    {	// 1: BT.709  (Full)
        1.00000000,  0.00000000,  1.57480000,
        1.00000000, -0.18732600, -0.46812400,
        1.00000000,  1.85560000,  0.00000000
    },
    {	// 2: BT.601  (Full)
        1.00000000,  0.00000000,  1.40200000,
        1.00000000, -0.34413600, -0.71413600,
        1.00000000,  1.77200000,  0.00000000
    }
};

inline float3 YUVToRGBFull(float3 yuv)
{
    yuv.yz -= 0.5;
    return mul(coefs[Config.coefsIndex], yuv);
}
#else
// TODO: RGBLimitedToFull + Linears (transfer from .cs)
static const float rgbOffset = 16.0 / 255.0;
static const float rgbScale = 255.0 / 219.0;
#endif

// FILTERS

#if defined(dFilters)
#pragma warning( disable: 4000 )
inline float3 Hue(float3 rgb, float angle)
{
    if (angle == 0)
        return rgb;

    static const float3x3 hueBase = float3x3(
        0.299,  0.587,  0.114,
        0.299,  0.587,  0.114,
        0.299,  0.587,  0.114
    );

    static const float3x3 hueCos = float3x3(
         0.701, -0.587, -0.114,
        -0.299,  0.413, -0.114,
        -0.300, -0.588,  0.886
    );
    
    static const float3x3 hueSin = float3x3(
         0.168,  0.330, -0.497,
        -0.328,  0.035,  0.292,
         1.250, -1.050, -0.203
    );

    float c = cos(angle);
    float s = -sin(angle);

    return mul(hueBase + c * hueCos + s * hueSin, rgb);
}

inline float3 Saturation(float3 rgb, float saturation)
{
    if (saturation == 1.0)
        return rgb;

    static const float3 kBT709 = float3(0.2126, 0.7152, 0.0722);

    float luminance = dot(rgb, kBT709);
    return lerp(luminance.rrr, rgb, saturation);
}
inline float Contrast(float y, float contrast)
{
    if (contrast == 1.0)
        return y;

    y = saturate((y - 0.0625) / 0.85546875);

    y = lerp(
        y,
        pow(y, 2.0 - contrast),
        smoothstep(0.0, 1.0, y));

    return 0.0625 + y * 0.85546875;
}
#pragma warning( enable: 4000 )
#endif

// ICC PROFILES

#if defined(dICC)
Texture2D       IccLut          : register(t4);

#define ICC_LUT_SIZE 33.0

inline float3 ApplyICC(float3 c)
{
    c = saturate(c);

    float b = c.b * (ICC_LUT_SIZE - 1.0);

    float b0 = floor(b);
    float b1 = min(b0 + 1.0, ICC_LUT_SIZE - 1.0);
    float bf = b - b0;

    float r = c.r * (ICC_LUT_SIZE - 1.0);
    float g = c.g * (ICC_LUT_SIZE - 1.0);

    float width = ICC_LUT_SIZE * ICC_LUT_SIZE;

    float2 uv0 = float2(
        (b0 * ICC_LUT_SIZE + r + 0.5) / width,
        (g + 0.5) / ICC_LUT_SIZE);

    float2 uv1 = float2(
        (b1 * ICC_LUT_SIZE + r + 0.5) / width,
        (g + 0.5) / ICC_LUT_SIZE);

    float3 c0 = IccLut.SampleLevel(Sampler, uv0, 0).rgb;
    float3 c1 = IccLut.SampleLevel(Sampler, uv1, 0).rgb;

    return lerp(c0, c1, bf);
}
#endif

// PANORAMIC (360)

#if defined(dPano360)
struct PanoData
{
    float4 panoParams;   // yaw degrees, pitch degrees, zoom, fov degrees
    float  aspectRatio;
    float3 padding;
    float4 sourceRegion;
};

cbuffer PanoConfig : register(b3)
{
    PanoData Pano;
};

inline float3 PanoRotateXY(float3 p, float2 angle)
{
    float2 c = cos(angle);
    float2 s = sin(angle);
    p = float3(p.x, c.x * p.y + s.x * p.z, -s.x * p.y + c.x * p.z);
    return float3(c.y * p.x + s.y * p.z, p.y, -s.y * p.x + c.y * p.z);
}

inline float2 PanoProject(float2 uv)
{
    const float PI_PANO      = 3.1415926535897932384626433832795;
    const float DEG2RAD_PANO = 0.01745329251994329576923690768489;

    float2 sampleUV = uv - 0.5;
    float hfovRad = Pano.panoParams.w * DEG2RAD_PANO;
    float vfovRad = 2.0 * atan(tan(hfovRad * 0.5) / Pano.aspectRatio);
    float3 camDir = normalize(float3(
        -sampleUV.x * tan(hfovRad * 0.5),
         sampleUV.y * tan(vfovRad * 0.5),
         Pano.panoParams.z));

    float3 camRot = float3(
        Pano.panoParams.x * DEG2RAD_PANO,
        Pano.panoParams.y * DEG2RAD_PANO, 0.0);

    float3 rd = normalize(PanoRotateXY(camDir, camRot.yx));

    return float2(atan2(rd.z, rd.x) + PI_PANO, acos(clamp(-rd.y, -1.0, 1.0))) / float2(2.0 * PI_PANO, PI_PANO);
}

#if defined(dPanoWrap) && !defined(dHDRDetect)
// Bilinear longitude sampling wraps within the valid source region, including padded textures.
inline float4 PanoSample(Texture2D tex, float2 uv)
{
    uint width, height;
    tex.GetDimensions(width, height);
    float2 dimensions = float2(width, height);
    // Tolerate rounding of normalized integer crop boundaries.
    float2 first = ceil(Pano.sourceRegion.xy * dimensions - 0.01);
    float2 end = floor(Pano.sourceRegion.zw * dimensions + 0.01);
    float2 size = max(end - first, float2(1.0, 1.0));
    float x = (uv.x * width - first.x) - 0.5;
    float left = floor(x);
    float blend = frac(x);
    float x0 = first.x + (left - floor(left / size.x) * size.x) + 0.5;
    float x1 = first.x + ((left + 1.0) - floor((left + 1.0) / size.x) * size.x) + 0.5;
    float y = clamp(uv.y * height, first.y + 0.5, first.y + size.y - 0.5) / height;
    return lerp(tex.SampleLevel(Sampler, float2(x0 / width, y), 0),
                tex.SampleLevel(Sampler, float2(x1 / width, y), 0), blend);
}
#endif
#endif

inline float4 ReadChroma(Texture2D tex, float2 pos)
{
#if defined(dPanoWrap) && !defined(dHDRDetect)
    return PanoSample(tex, pos);
#else
    return tex.SampleLevel(Sampler, pos, 0);
#endif
}

inline float ChromaFieldIndex(float2 uv)
{
    float lumaY = (Config.chromaField.w != 0.0 ? 1.0 - uv.y : uv.y) * Config.chromaField.x;
    return 2.0 * frac(floor(lumaY) * 0.5);
}

inline float4 SampleChromaRegion(Texture2D tex, float2 uv, float2 first, float2 last, float field)
{
    float2 pos = clamp(ChromaUV(uv), first, last);
#if defined(dChromaFields)
    // Chroma rows for the two fields alternate in the texture. Interpolate within one field.
    float lumaY = (Config.chromaField.w != 0.0 ? 1.0 - uv.y : uv.y) * Config.chromaField.x - 0.5;
    float row = (lumaY - field - 2.0 * Config.chromaField.z) / Config.chromaField.y + field;
    if (Config.chromaField.w != 0.0)
    {
        float lastRow = 1.0 / Config.chromaTexel.y - 1.0;
        row = lastRow - row;
        field = 2.0 * frac((lastRow - field) * 0.5);
    }
    float tap = (row - field) * 0.5;
    float firstTap = ceil(((first.y / Config.chromaTexel.y - 0.5) - field) * 0.5 - 0.001);
    float lastTap = floor(((last.y / Config.chromaTexel.y - 0.5) - field) * 0.5 + 0.001);
    if (firstTap <= lastTap)
    {
        float2 rows = 2.0 * clamp(floor(tap) + float2(0, 1), firstTap, lastTap) + field + 0.5;
        rows *= Config.chromaTexel.y;
        return lerp(ReadChroma(tex, float2(pos.x, rows.x)), ReadChroma(tex, float2(pos.x, rows.y)), frac(tap));
    }
#endif
    return ReadChroma(tex, pos);
}

inline float4 SampleChroma(Texture2D tex, float2 uv)
{
#if defined(dChromaFields)
    return SampleChromaRegion(tex, uv, Config.chromaMin, Config.chromaMax, ChromaFieldIndex(uv));
#else
    return ReadChroma(tex, ChromaUV(uv));
#endif
}

inline float4 SampleSplitChroma(Texture2D tex, float2 uv, float2 low, float2 high)
{
    float2 first = (floor(low * Config.chromaScale / Config.chromaTexel) + 0.5) * Config.chromaTexel;
    float2 last = (ceil(high * Config.chromaScale / Config.chromaTexel) - 0.5) * Config.chromaTexel;
    return SampleChromaRegion(tex, uv, max(first, Config.chromaMin), min(last, Config.chromaMax), ChromaFieldIndex(uv));
}

inline float4 SampleLeftChroma(Texture2D tex, float2 uv)
{
    uv.x -= Config.uvOffset;
    // At full chroma width each output texel covers two source columns. The two bilinear
    // samples at half-texel offsets give a three-tap average centered on the left luma column.
    float halfWidth = Config.uvOffset * (Config.chromaTexel.x <= 2.0 * Config.uvOffset ? 1.0 : 0.0);
#if defined(dChromaFields)
    float row = floor(uv.y * Config.chromaField.x * 0.5);
    float field = 2.0 * frac(row * 0.5);
    uv.y = (2.0 * row - field + 1.5) / Config.chromaField.x;
    if (halfWidth > 0.0)
        return 0.5 * (SampleChromaRegion(tex, uv - float2(halfWidth, 0), Config.chromaMin, Config.chromaMax, field) +
                      SampleChromaRegion(tex, uv + float2(halfWidth, 0), Config.chromaMin, Config.chromaMax, field));
    return SampleChromaRegion(tex, uv, Config.chromaMin, Config.chromaMax, field);
#else
    if (halfWidth > 0.0)
        return 0.5 * (SampleChroma(tex, uv - float2(halfWidth, 0)) + SampleChroma(tex, uv + float2(halfWidth, 0)));
    return SampleChroma(tex, uv);
#endif
}

"u8;

    static ReadOnlySpan<byte> PS_MAIN => @"
struct PSInput
{
    float4 Position : SV_POSITION;
    float2 Texture  : TEXCOORD0;
    float2 ViewTexture : TEXCOORD1;
};

float4 main(PSInput input) : SV_TARGET
{
    float4 color;

#if defined(dPano360) && !defined(dHDRDetect)
    input.Texture = lerp(Pano.sourceRegion.xy, Pano.sourceRegion.zw, PanoProject(input.ViewTexture));
#endif

#if defined(dPanoWrap) || defined(dHDRDetect)
    float2 videoUV = input.Texture;
#else
    float2 videoUV = clamp(input.Texture, Config.videoBounds.xy, Config.videoBounds.zw);
#endif

"u8;
}
