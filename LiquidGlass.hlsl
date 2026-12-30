// LiquidGlass.hlsl  —  Apple-style Liquid Glass Optical Lens & 1px Directional Fresnel Rim (PS 3.0)
// Eliminates thick inner neon glow and opaque black center; applies subtle squircle edge refraction
// and a crisp ~1px directional top-left reflective catchlight over the pre-blurred backdrop snapshot.

#ifndef QUALITY
#define QUALITY 1
#endif

sampler2D Input : register(s0);

float4 Geo         : register(c0);   // halfWidth, halfHeight (px), cornerRadius (px), pad (px)
float4 Size        : register(c1);   // totalWidth, totalHeight (px), bezelWidth (px), squircleExp
float4 Opt         : register(c2);   // refractionPx, dispersion, microBlurPx, saturation
float4 TintDark    : register(c3);   // rgb + alpha (Dark mode tint)
float4 TintLight   : register(c4);   // rgb + alpha (Light mode tint)
float4 Light       : register(c5);   // pointerX, pointerY, pointerStrength, lightAngleRad (-2.356 = top-left)
float4 Adapt       : register(c6);   // mode (0=Dark..1=Light), rimStrength, ditherSeed, clearScrim
float4 BaseCol     : register(c7);   // fallback rgb, thicknessFactor (a)
float4 SpecularCol : register(c8);   // directional rim sheen rgb

float hash12(float2 p)
{
    float3 p3 = frac(float3(p.x, p.y, p.x) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float sdSquircleBox(float2 p, float2 b, float r, float n)
{
    float2 q  = abs(p) - b + r;
    float2 qp = max(q, 0.0) + 1e-4;
    float2 qn = pow(qp, n);
    float corner = pow(qn.x + qn.y, 1.0 / n);
    return min(max(q.x, q.y), 0.0) + corner - r;
}

float3 sampleBackdrop(float2 pos, float2 lensSize)
{
    float2 uv = saturate(pos / max(lensSize, float2(1.0, 1.0)));
    float4 c = tex2Dlod(Input, float4(uv.x, uv.y, 0.0, 0.0));
    return lerp(BaseCol.rgb, c.rgb, c.a);
}

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 lensSize = Size.xy;
    float2 px = uv * lensSize;
    float2 p  = px - lensSize * 0.5;

    float2 b = Geo.xy;
    float  r = min(Geo.z, min(b.x, b.y));
    float  n = max(Size.w, 2.0);

    float sd    = sdSquircleBox(p, b, r, n);
    float cover = saturate(0.5 - sd);
    if (cover <= 0.0) return float4(0.0, 0.0, 0.0, 0.0);

    float2 g = float2(
        sdSquircleBox(p + float2(1.0, 0.0), b, r, n) - sdSquircleBox(p - float2(1.0, 0.0), b, r, n),
        sdSquircleBox(p + float2(0.0, 1.0), b, r, n) - sdSquircleBox(p - float2(0.0, 1.0), b, r, n));
    float2 nrm = normalize(g + 1e-5);

    // Subtle physical glass edge refraction (confined strictly to outer 4..6 px rim, zero thick inner halo)
    float depth = max(-sd, 0.0);
    float bezel = max(Size.z, 1.5);
    float u     = 1.0 - saturate(depth / bezel);
    float mag   = (u * u) * Opt.x * BaseCol.a;
    float2 dir  = -nrm;

#if QUALITY >= 1
    float k = Opt.y;
    float cr = sampleBackdrop(px + dir * mag * (1.0 - k), lensSize).r;
    float cg = sampleBackdrop(px + dir * mag,             lensSize).g;
    float cb = sampleBackdrop(px + dir * mag * (1.0 + k), lensSize).b;
    float3 col = float3(cr, cg, cb);
#else
    float3 col = sampleBackdrop(px + dir * mag, lensSize);
#endif

    float luma = dot(col, float3(0.2126, 0.7152, 0.0722));
    col = lerp(float3(luma, luma, luma), col, Opt.w);

    // Gentle translucent depth tint (never opaque black)
    float4 tint = lerp(TintDark, TintLight, Adapt.x);
    col = lerp(col, tint.rgb, tint.a);

    // Ultra-thin ~1px directional reflective rim: brightest at top-left (-0.707, -0.707), smooth falloff elsewhere
    float3 sheenRgb = max(SpecularCol.rgb, float3(0.6, 0.6, 0.6));
    float2 L   = float2(cos(Light.w), sin(Light.w));
    float ndl  = saturate(dot(nrm, L) * 0.5 + 0.5);
    float directional = 0.14 + 0.86 * pow(ndl, 2.2);
    float thinRim = saturate(1.0 - abs(sd + 0.55) / 0.85);
    col += thinRim * directional * Adapt.y * 0.34 * sheenRgb;

    // Anti-banding dither
    col += (hash12(px + Adapt.z) - 0.5) * (1.5 / 255.0);

    return float4(saturate(col) * cover, cover);
}
