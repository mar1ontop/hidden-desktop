// HLSL Pixel Shader 3.0 for Direct3D WPF Hardware Acceleration
// Dynamic Multi-Style Ambient Shader with Curled Omnidirectional Motion, Radial Breathing & Rubber-Band Elasticity
// Supported Styles (register c8):
// 0.0 = Fluid Waves (Default 2-Octave Domain Warped Liquid Plasma with Curling 2D Eddies)
// 1.0 = Lava Lamp (Metaballs in Lissajous Orbital Closed Loops)
// 2.0 = Aurora Curtains (Horizontal Silk Undulation & Vertical Shimmer)
// 3.0 = Crystal Caustics (Radial Breathing Voronoi Cellular Light Web)
// 4.0 = Breathing Orbs (Pulsing Radial Glowing Spheres with Orbital Precession)
// 5.0 = Floating Bokeh (Curved Diagonal Atmospheric Bokeh Embers)
// 6.0 = Nebula Vortex (Polar Celestial Spiral with Gentle Orbital Center Drift)
// 7.0 = Ripple Waves (Concentric Undulating Water Wavefronts with Shifting Epicenters)

sampler2D s0 : register(s0);
sampler2D s1 : register(s1);

float u_time          : register(C0);
float u_intensity     : register(C1);
float4 u_domColor     : register(C2);
float4 u_accColor     : register(C3);
float4 u_deepColor    : register(C4);
float u_scrollOffset  : register(C5);
float u_scrollVelocity: register(C6);
float u_textureBlend  : register(C7);
float u_shapeStyle    : register(C8);

float3 mod289(float3 x) { return x - floor(x * (1.0 / 289.0)) * 289.0; }
float2 mod289(float2 x) { return x - floor(x * (1.0 / 289.0)) * 289.0; }
float3 permute(float3 x) { return mod289(((x * 34.0) + 1.0) * x); }

float snoise(float2 v)
{
    const float4 C = float4(0.211324865405187, 0.366025403784439,
                            -0.577350269189626, 0.024390243902439);
    float2 i  = floor(v + dot(v, C.yy));
    float2 x0 = v - i + dot(i, C.xx);
    float2 i1 = (x0.x > x0.y) ? float2(1.0, 0.0) : float2(0.0, 1.0);
    float4 x12 = x0.xyxy + C.xxzz;
    x12.xy -= i1;
    i = mod289(i);
    float3 p = permute(permute(i.y + float3(0.0, i1.y, 1.0)) + i.x + float3(0.0, i1.x, 1.0));
    float3 m = max(0.5 - float3(dot(x0, x0), dot(x12.xy, x12.xy), dot(x12.zw, x12.zw)), 0.0);
    m = m * m; m = m * m;
    float3 x = 2.0 * frac(p * C.www) - 1.0;
    float3 h = abs(x) - 0.5;
    float3 ox = floor(x + 0.5);
    float3 a0 = x - ox;
    m *= 1.79284291400159 - 0.85373472095314 * (a0 * a0 + h * h);
    float3 g;
    g.x = a0.x * x0.x + h.x * x0.y;
    g.yz = a0.yz * x12.xz + h.yz * x12.yw;
    return 130.0 * dot(m, g);
}

float hash(float3 p)
{
    p = frac(p * 0.1031);
    p += dot(p, p.zyx + 31.32);
    return frac((p.x + p.y) * p.z);
}

float2 hash2(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

float voronoi(float2 uv, float t)
{
    float2 g = floor(uv);
    float2 f = frac(uv);
    float minDist = 1.0;
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            float2 lattice = float2(x, y);
            float2 offset = hash2(g + lattice);
            offset = 0.5 + 0.45 * sin(t * 1.5 + 6.2831 * offset);
            float2 d = lattice + offset - f;
            minDist = min(minDist, length(d));
        }
    }
    return minDist;
}

float4 main(float2 uv : TEXCOORD0) : COLOR
{
    float t = u_time * 0.65;
    // Compute the liquid response per pixel on the GPU. The CPU supplies only
    // the actual scroll offset and a decaying input velocity; no per-frame
    // spring integration or displacement bookkeeping is needed on the UI thread.
    float velocityMagnitude = saturate(abs(u_scrollVelocity) * 0.0003);
    float velocityDirection = sign(u_scrollVelocity);
    float gpuLiquidPulse = velocityDirection * velocityMagnitude
                         * (0.012 + 0.010 * sin(t * 0.75));
    float rubberBandOffset = (u_scrollOffset * 0.0016) + gpuLiquidPulse;

    // Omnidirectional Curling Drift: lazy Lissajous closed loop wandering without unidirectional elevator drift
    float2 idleDrift = float2(
        sin(t * 0.35) * 0.12 + cos(t * 0.22) * 0.06,
        cos(t * 0.28) * 0.14 + sin(t * 0.40) * 0.08
    );

    float2 noiseUV = float2(uv.x * 1.15 + idleDrift.x, (uv.y * 1.25) + rubberBandOffset + idleDrift.y);

    // Primary simplex noise octaves with 2D swirling currents
    float n1 = snoise(noiseUV * 0.55 + float2(sin(t * 0.35) * 0.45, cos(t * 0.28) * 0.40));
    float n2 = snoise(noiseUV * 1.05 + float2(-n1 * 0.35 + cos(t * 0.30) * 0.25, n1 * 0.40 + sin(t * 0.25) * 0.25));

    float shapeFactor1 = n1 * 0.60 + 0.50 + uv.y * 0.35;
    float shapeFactor2 = n2 * 0.55 + 0.50 + (1.0 - uv.y) * 0.35;
    float warpAmount = (n1 * 0.60 + n2 * 0.40) * 0.22 * u_intensity;

    int style = int(u_shapeStyle + 0.5);

    if (style == 1) // Lava Lamp (Metaballs in Lissajous Orbital Closed Loops)
    {
        float2 p1 = float2(0.35 + 0.24 * sin(t * 0.70), 0.30 + 0.22 * cos(t * 0.55));
        float2 p2 = float2(0.65 + 0.20 * cos(t * 0.65), 0.60 + 0.24 * sin(t * 0.80));
        float2 p3 = float2(0.48 + 0.26 * sin(t * 0.50 + 1.8), 0.75 + 0.18 * cos(t * 0.60 + 1.2));
        float2 p4 = float2(0.52 + 0.24 * cos(t * 0.45 + 3.0), 0.42 + 0.26 * sin(t * 0.75 + 2.5));

        float d1 = length(uv - p1);
        float d2 = length(uv - p2);
        float d3 = length(uv - p3);
        float d4 = length(uv - p4);

        float field = (0.04 / (d1 * d1 + 0.04)) + (0.04 / (d2 * d2 + 0.04))
                    + (0.035 / (d3 * d3 + 0.035)) + (0.035 / (d4 * d4 + 0.035));

        shapeFactor1 = saturate(field * 0.35 + n1 * 0.25);
        shapeFactor2 = saturate((field - 0.5) * 0.55 + n2 * 0.30);
        warpAmount = (saturate(field * 0.4) - 0.5) * 0.25 * u_intensity;
    }
    else if (style == 2) // Aurora Curtains (Horizontal Silk Sway & Vertical Shimmer)
    {
        float sX = uv.x + sin(uv.y * 2.2 + t * 0.6) * 0.18 + cos(t * 0.4) * 0.10;
        float wave1 = sin(sX * 5.5 + t * 0.85);
        float wave2 = cos(sX * 8.5 - uv.y * 2.0 + sin(t * 0.5) * 1.5);
        float curtain = saturate(0.5 + 0.5 * (wave1 * 0.6 + wave2 * 0.4));
        float verticalDrape = smoothstep(0.05, 0.95, uv.y + 0.12 * wave1 + idleDrift.y * 0.5);

        shapeFactor1 = saturate(curtain * 0.75 + verticalDrape * 0.35 + n1 * 0.15);
        shapeFactor2 = saturate((1.0 - curtain) * 0.70 + (1.0 - verticalDrape) * 0.30);
        warpAmount = (wave1 * 0.15 + wave2 * 0.08) * u_intensity;
    }
    else if (style == 3) // Crystal Caustics (Radial Breathing Voronoi)
    {
        float2 cUv = uv * 3.2 + float2(sin(t * 0.4) * 0.25, cos(t * 0.35) * 0.25) + float2(0.0, rubberBandOffset * 0.8);
        float v1 = voronoi(cUv, t * 0.55);
        float v2 = voronoi(cUv * 1.6 + float2(cos(t * 0.3) * 0.2, sin(t * 0.25) * 0.2), t * 0.4);
        float caustic = saturate(1.0 - (v1 * 0.65 + v2 * 0.35));
        caustic = pow(max(caustic, 0.0), 1.8);

        shapeFactor1 = saturate(caustic * 0.80 + n1 * 0.20);
        shapeFactor2 = saturate((1.0 - caustic) * 0.75 + n2 * 0.25);
        warpAmount = (caustic - 0.5) * 0.18 * u_intensity;
    }
    else if (style == 4) // Breathing Orbs (Radial Glowing Spheres in Lazy Elliptical Orbits)
    {
        float2 orb1Center = float2(0.45 + 0.22 * cos(t * 0.45), 0.35 + 0.18 * sin(t * 0.50));
        float2 orb2Center = float2(0.55 + 0.20 * sin(t * 0.40), 0.68 + 0.20 * cos(t * 0.48));
        float r1 = 0.42 + 0.14 * sin(t * 1.1);
        float r2 = 0.46 + 0.15 * cos(t * 0.95);

        float o1 = saturate(1.0 - length(uv - orb1Center) / r1);
        float o2 = saturate(1.0 - length(uv - orb2Center) / r2);
        o1 = o1 * o1 * (3.0 - 2.0 * o1);
        o2 = o2 * o2 * (3.0 - 2.0 * o2);

        shapeFactor1 = saturate(o1 * 0.75 + n1 * 0.25);
        shapeFactor2 = saturate(o2 * 0.75 + n2 * 0.25);
        warpAmount = (o1 - o2) * 0.15 * u_intensity;
    }
    else if (style == 5) // Floating Bokeh (Curved Diagonal Atmospheric Bokeh Embers)
    {
        float bokeh = 0.0;
        for (int b = 0; b < 5; b++)
        {
            float fi = float(b);
            float speed = 0.35 + fi * 0.12;
            float bX = 0.50 + 0.35 * sin(t * 0.5 + fi * 1.3) + 0.10 * cos(t * 0.8 + fi * 2.1);
            float bY = 0.50 + 0.38 * cos(t * speed + fi * 1.5) + rubberBandOffset * 0.2;
            float radius = 0.14 + 0.05 * sin(t * 0.9 + fi);
            float d = length(uv - float2(bX, bY));
            bokeh += (1.0 - smoothstep(radius * 0.35, radius, d)) * (0.38 + 0.16 * cos(t + fi));
        }

        shapeFactor1 = saturate(bokeh * 0.65 + n1 * 0.35);
        shapeFactor2 = saturate((1.0 - bokeh * 0.5) * 0.60 + n2 * 0.40);
        warpAmount = (bokeh * 0.20 + n1 * 0.10) * u_intensity;
    }
    else if (style == 6) // Nebula Vortex (Polar Celestial Swirl with Orbiting Center)
    {
        float2 center = float2(0.50 + sin(t * 0.30) * 0.08, 0.50 + cos(t * 0.25) * 0.08 + rubberBandOffset * 0.4);
        float2 toCenter = uv - center;
        float dist = length(toCenter);
        float angle = atan2(toCenter.y, toCenter.x + 1e-6);
        float spiral = angle + 2.2 * exp(-dist * 1.6) - t * 0.35;
        float arm = 0.5 + 0.5 * sin(spiral * 2.0 + dist * 6.0);

        shapeFactor1 = saturate(arm * 0.70 + (1.0 - dist) * 0.30);
        shapeFactor2 = saturate((1.0 - arm) * 0.65 + n2 * 0.35);
        warpAmount = (arm - 0.5) * 0.20 * u_intensity;
    }
    else if (style == 7) // Ripple Waves (Concentric Undulating Water Wavefronts with Shifting Epicenters)
    {
        float2 rip1 = float2(0.42 + sin(t * 0.40) * 0.12, 0.36 + cos(t * 0.35) * 0.10);
        float2 rip2 = float2(0.58 + cos(t * 0.38) * 0.12, 0.64 + sin(t * 0.42) * 0.10);
        float d1 = length(uv - rip1);
        float d2 = length(uv - rip2);
        float r1 = sin(d1 * 22.0 - t * 2.2) * exp(-d1 * 1.3);
        float r2 = sin(d2 * 18.0 - t * 1.8) * exp(-d2 * 1.3);
        float ripple = saturate(0.5 + 0.45 * (r1 + r2));

        shapeFactor1 = saturate(ripple * 0.75 + n1 * 0.25);
        shapeFactor2 = saturate((1.0 - ripple) * 0.70 + n2 * 0.30);
        warpAmount = (r1 + r2) * 0.12 * u_intensity;
    }

    // Domain Warp Displacement
    float warpedY = uv.y + rubberBandOffset + (idleDrift.y * 0.70) + warpAmount;
    float mirroredY = 1.0 - abs(frac(warpedY * 0.5) * 2.0 - 1.0);
    float2 sampleUV = clamp(float2(uv.x, mirroredY), 0.0, 1.0);

    // Sample blurred artwork textures with crossfade
    float4 tex0 = tex2D(s0, sampleUV);
    float4 tex1 = tex2D(s1, sampleUV);
    float3 color = lerp(tex0.rgb, tex1.rgb, saturate(u_textureBlend));

    // Dynamic shape color blending: deep wins only the deepest troughs so the
    // dominant/accent blobs own the field and read as distinct shapes.
    float3 synthColor = lerp(u_domColor.rgb, u_accColor.rgb, saturate(shapeFactor1));
    synthColor = lerp(synthColor, u_deepColor.rgb, saturate(shapeFactor2 * 0.55));

    // Dark artwork stays closer to its blurred texture. The response is wide on
    // purpose: a narrow knee flipped the mix in a few frames whenever a scroll
    // approached a lighter or darker panel, which read as a colour cut.
    float domLum = dot(u_domColor.rgb, float3(0.2126, 0.7152, 0.0722));
    float mixAmt = lerp(0.38, 0.58, smoothstep(0.03, 0.62, domLum));

    // Mix sampled texture with shape color
    color = lerp(color, synthColor, mixAmt);

    // Saturation Bloom (constant: scroll no longer boosts color)
    float satBloom = 1.52;
    float gray = dot(color, float3(0.2126, 0.7152, 0.0722));
    color = lerp(float3(gray, gray, gray), color, satBloom);

    // Dithering noise to eliminate color banding (modularized time to prevent float mantissa overflow)
    float timeMod = fmod(u_time, 3600.0);
    float noise = hash(float3(floor(uv * 1000.0), floor(timeMod * 60.0)));
    color += (noise - 0.5) * 0.010;

    return float4(saturate(color), 1.0);
}
