namespace FlyleafLib.MediaFramework.MediaRenderer;

internal static partial class ShaderCompiler
{
    static ReadOnlySpan<byte> PS_360 => @"
inline float4 ReadVideo(PSInput input);

struct QuadViewData
{
    float4 view;
    float4 rotation;
};

struct LensData
{
    float4 circle;
    float4 limits;
    float4 right;
    float4 down;
    float4 forward;
};

struct PanoData
{
    float4 view;         // view slopes, yaw radians, inverse lens half-FOV
    float4 rotation;     // cos(yaw), sin(yaw), cos(pitch), sin(pitch)
    float4 sourceRegion;
    float4 fisheyeCircle;
    QuadViewData quad[4];
    LensData leftLens;
    LensData rightLens;
};

cbuffer PanoConfig : register(b3)
{
    PanoData Pano;
};

static const float PI_PANO = 3.14159265358979323846;

inline float3 PanoViewRay(float2 uv, float slope, float2 pitch)
{
    float3 ray = float3((uv - 0.5) * slope * float2(-1.0, Pano.view.y), 1.0);
    ray.yz = float2(dot(ray.yz, pitch), dot(ray.yz, float2(-pitch.y, pitch.x)));
    return ray;
}

inline float3 PanoYaw(float3 ray)
{
    float2 yaw = Pano.rotation.xy;
    ray.xz = float2(dot(ray.xz, yaw), dot(ray.xz, float2(-yaw.y, yaw.x)));
    return ray;
}

inline float2 PanoProject(float2 uv)
{
    float3 rd = normalize(PanoYaw(PanoViewRay(uv, Pano.view.x, Pano.rotation.zw)));
    return float2(atan2(rd.z, rd.x) + PI_PANO, acos(clamp(-rd.y, -1.0, 1.0))) / float2(2.0 * PI_PANO, PI_PANO);
}

#if defined(dFisheye)
inline bool FisheyeProject(float2 uv, out float2 source)
{
#if defined(dFisheyeQuad)
    float2 grid = clamp(uv * 2.0, 0.0, 1.999999);
    int2 cell = (int2)grid;
    QuadViewData tile = Pano.quad[cell.y * 2 + cell.x];
    uv = grid - cell;
#endif
#if defined(dFisheyePanorama)
    float sine, cosine;
#if defined(dFisheyeQuad)
    sincos(tile.view.x + (uv.x - 0.5) * tile.view.y, sine, cosine);
    float2 lens = float2(-sine, cosine) * (tile.view.z + (0.5 - uv.y) * tile.view.w);
#else
    sincos((uv.x - 0.5) * (2.0 * PI_PANO) - Pano.view.z, sine, cosine);
    float2 lens = float2(-sine, cosine) * (1.0 - uv.y);
#endif
#else
#if defined(dFisheyeQuad)
    float3 ray = PanoViewRay(uv, tile.view.x, tile.rotation.zw);
    float2 azimuth = tile.rotation.xy;
    ray.xy = float2(dot(ray.xy, float2(azimuth.x, -azimuth.y)), dot(ray.xy, azimuth.yx));
#else
    float3 ray = PanoYaw(PanoViewRay(uv, Pano.view.x, Pano.rotation.zw));
#endif
    // For an equidistant lens, image radius is proportional to the angle off axis.
    float planarLength = length(ray.xy);
    float radius = atan2(planarLength, ray.z) * Pano.view.w;
    float2 lens = float2(-ray.x, ray.y) * (radius / max(planarLength, 1e-6));
#endif
    source = Pano.fisheyeCircle.xy + Pano.fisheyeCircle.zw * lens;
#if !defined(dFisheyePanorama)
    if (radius > 1.0)
        return false;
#endif
    return all(source >= 0.0) && all(source <= 1.0);
}
#endif

#if defined(dPanoWrap)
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

#if defined(dDualFisheye)
inline bool DualLensUV(float3 ray, float forward, LensData lens, out float2 uv)
{
    uv = 0.0;
    if (forward < lens.limits.y)
        return false;

    float2 plane = float2(-dot(ray, lens.right.xyz), dot(ray, lens.down.xyz));
    float planarLength = length(plane);
    float radius = atan2(planarLength, forward) * lens.limits.x;
    float2 source = lens.circle.xy + lens.circle.zw * plane * (radius / max(planarLength, 1e-6));
    float2 limits = lens.limits.zw;
    if (limits.x >= limits.y || source.x < limits.x || source.x > limits.y ||
        source.y < Pano.sourceRegion.y || source.y > Pano.sourceRegion.w)
        return false;

    // Keep bilinear taps in the lens, including the offset of subsampled chroma.
    float texel = Config.videoTexel.x;
    if (Config.chromaTexel.x < 1.0)
        texel = max(texel, (Config.chromaTexel.x + 2.0 * abs(Config.chromaOffset.x)) / Config.chromaScale.x);
    float margin = 0.5 * min(texel, limits.y - limits.x);
    uv = float2(clamp(source.x, limits.x + margin, limits.y - margin), source.y);
    return true;
}

inline bool ReadDualFisheye(inout PSInput input, out float4 color)
{
    color = 0.0;
#if defined(dFisheyePanorama)
    float sinLon, cosLon, sinLat, cosLat;
    sincos((input.ViewTexture.x - 0.5) * (2.0 * PI_PANO) - Pano.view.z, sinLon, cosLon);
    sincos((input.ViewTexture.y - 0.5) * PI_PANO, sinLat, cosLat);
    float3 ray = float3(-sinLon * cosLat, sinLat, cosLon * cosLat);
#else
    float3 ray = normalize(PanoYaw(PanoViewRay(input.ViewTexture, Pano.view.x, Pano.rotation.zw)));
#endif
    float leftForward = dot(ray, Pano.leftLens.forward.xyz);
    float rightForward = dot(ray, Pano.rightLens.forward.xyz);
    float2 leftUV, rightUV;
    bool leftValid = DualLensUV(ray, leftForward, Pano.leftLens, leftUV);
    bool rightValid = DualLensUV(ray, rightForward, Pano.rightLens, rightUV);

    [branch] if (leftValid && rightValid)
    {
        // The weight falls to zero at each calibrated lens boundary.
        float leftMargin = leftForward - Pano.leftLens.limits.y;
        float rightMargin = rightForward - Pano.rightLens.limits.y;
        float blend = smoothstep(0.0, 1.0, rightMargin / max(leftMargin + rightMargin, 1e-6));
        input.Texture = leftUV;
        float4 leftColor = ReadVideo(input);
        input.Texture = rightUV;
        float4 rightColor = ReadVideo(input);
        input.Texture = blend < 0.5 ? leftUV : rightUV;
        color = lerp(leftColor, rightColor, blend);
        return true;
    }

    if (!(leftValid || rightValid))
        return false;
    input.Texture = leftValid ? leftUV : rightUV;
    color = ReadVideo(input);
    return true;
}
#endif

"u8;

    static ReadOnlySpan<byte> PS_360_SAMPLE => @"
#if !defined(dDualFisheye)
#if defined(dFisheye)
    float2 sourceUV;
    if (!FisheyeProject(input.ViewTexture, sourceUV))
        return float4(0.0, 0.0, 0.0, 1.0);
#else
    float2 sourceUV = PanoProject(input.ViewTexture);
#endif
    input.Texture = lerp(Pano.sourceRegion.xy, Pano.sourceRegion.zw, sourceUV);
#endif

#if defined(dDualFisheye)
    float4 color;
    if (!ReadDualFisheye(input, color))
        return float4(0.0, 0.0, 0.0, 1.0);
#else
    float4 color = ReadVideo(input);
#endif

"u8;
}
