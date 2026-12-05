// GUO L4 procedural terrain material block, shared by the grid probe
// (terrain_materials.gdshader) and the in-game land shader
// (procedural_land.gdshader).
//
// No textures, no image files, no sidecar. Everything is generated from
// world-space metres. The material block is independent of canvas_item:
// a wrapper supplies world XZ and calls surface_at() / shade_surface().
//
// world_scale is metres per grid cell in the probe and metres per canvas
// pixel in the land shader.

// Metric size of one grid cell in the probe, or metres per canvas pixel in
// the land shader.
uniform float world_scale = 1.5;
uniform vec2 world_offset = vec2(0.0);
uniform vec3 light_direction = vec3(-0.55, -0.62, 0.60);
uniform vec3 light_color = vec3(1.00, 0.95, 0.86);
uniform float light_energy = 1.25;
uniform vec3 sky_color = vec3(0.46, 0.57, 0.72);
uniform vec3 ground_color = vec3(0.19, 0.16, 0.12);
uniform float normal_strength = 0.72;
uniform float exposure = 1.15;
uniform float moisture_bias = 0.0;
uniform float detail = 1.0;

// PBR tuning. Roughness/specular are scales over the per-material values.
uniform float roughness_scale = 1.0;
uniform float specular_scale = 1.0;
uniform float height_strength = 1.0;
// 0 = procedural lighting only; 1 = fully blend the game land-light scalar.
uniform float game_light_mix = 0.0;
// Live client-light multipliers. sun_moon_brightness is the UO+ sun/moon
// slider (0..2, 1 = default). It scales both the direct sun/moon term and the
// ambient, so 0% is true 0; the small albedo pedestal below is not a floor.
// classic_light is the canvas light level when UseCustomLightLevel is on
// (0.0625..1.0, 1 = no custom level); it scales ambient only. get_light()
// stays a separate terrain-shadow sample.
uniform float sun_moon_brightness = 1.0;
uniform float classic_light = 1.0;

const float TWO_PI = 6.28318530718;

// ---------------------------------------------------------------------------
// Integer hash, value noise, fbm, Voronoi.
// ---------------------------------------------------------------------------

uint uhash(uint x)
{
    x ^= x >> 16u;
    x *= 0x7feb352du;
    x ^= x >> 15u;
    x *= 0x846ca68bu;
    x ^= x >> 16u;
    return x;
}

float uhash01(uint h)
{
    return float(h >> 8u) * (1.0 / 16777216.0);
}

float hash21(vec2 p)
{
    ivec2 ip = ivec2(floor(p));
    uint a = uint(ip.x) + 0x9e3779b9u;
    uint b = uint(ip.y) + 0x85ebca6bu;
    return uhash01(uhash(a ^ uhash(b)));
}

vec2 hash22(vec2 p)
{
    ivec2 ip = ivec2(floor(p));
    uint a = uint(ip.x) + 0x9e3779b9u;
    uint b = uint(ip.y) + 0x85ebca6bu;
    uint h = uhash(a ^ uhash(b));
    return vec2(uhash01(h), uhash01(uhash(h + 0x165667b1u)));
}

vec2 rotate2(vec2 p, float a)
{
    float s = sin(a);
    float c = cos(a);
    return vec2(c * p.x - s * p.y, s * p.x + c * p.y);
}

float vnoise(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    float a = hash21(i);
    float b = hash21(i + vec2(1.0, 0.0));
    float c = hash21(i + vec2(0.0, 1.0));
    float d = hash21(i + vec2(1.0, 1.0));
    return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

// 1 - |2n-1|, the thin ridges of a value-noise field.
float vridge(vec2 p)
{
    return 1.0 - abs(2.0 * vnoise(p) - 1.0);
}

// Fades a layer once its lattice is close to the pixel footprint. aa is the
// larger of fwidth(world position) components, in metres.
float aa_fade(float freq, float aa)
{
    float x = aa * freq;
    return 1.0 - smoothstep(0.30, 0.78, x);
}

float fbm_aa(vec2 p, float base_freq, int octaves, float aa)
{
    vec2 q = p * base_freq;
    float sum = 0.0;
    float wsum = 0.0;
    float amp = 0.5;
    for (int i = 0; i < 6; i++)
    {
        if (i >= octaves)
        {
            break;
        }
        float f = base_freq * exp2(float(i));
        float fade = aa_fade(f, aa);
        sum += amp * fade * vnoise(q);
        wsum += amp * fade;
        q = rotate2(q, 0.47) * 2.03 + vec2(13.7, 5.9);
        amp *= 0.5;
    }
    return sum / max(wsum, 1e-5);
}

float ridged_fbm_aa(vec2 p, float base_freq, int octaves, float aa)
{
    vec2 q = p * base_freq;
    float sum = 0.0;
    float wsum = 0.0;
    float amp = 0.5;
    for (int i = 0; i < 6; i++)
    {
        if (i >= octaves)
        {
            break;
        }
        float f = base_freq * exp2(float(i));
        float fade = aa_fade(f, aa);
        sum += amp * fade * vridge(q);
        wsum += amp * fade;
        q = rotate2(q, 0.51) * 2.01 + vec2(7.1, 19.3);
        amp *= 0.5;
    }
    return sum / max(wsum, 1e-5);
}

struct VoronoiResult
{
    float f1;
    float f2;
    vec2 cell;
};

VoronoiResult voronoi2(vec2 p)
{
    vec2 n = floor(p);
    vec2 f = fract(p);
    float d1 = 8.0;
    float d2 = 8.0;
    vec2 id = n;
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            vec2 g = vec2(float(x), float(y));
            vec2 o = hash22(n + g);
            vec2 r = g + o - f;
            float d = dot(r, r);
            if (d < d1)
            {
                d2 = d1;
                d1 = d;
                id = n + g;
            }
            else if (d < d2)
            {
                d2 = d;
            }
        }
    }
    VoronoiResult v;
    v.f1 = sqrt(d1);
    v.f2 = sqrt(d2);
    v.cell = id;
    return v;
}

// ---------------------------------------------------------------------------
// Surface description. height is in metres; ao 0..1; spec is a multiplier;
// gloss 0..1 selects the specular exponent.
// ---------------------------------------------------------------------------

struct Surface
{
    vec3 albedo;
    float height;
    float ao;
    float spec;
    float gloss;
    // PBR-style fields. metallic is deliberately 0 for these ground materials.
    float roughness;
    float metallic;
    float f0;
    float wet;
};

// One short top-down blade per cell, checked over the 5x5 neighbourhood so a
// blade's far tip is not clipped when it crosses more than one cell.
// Returns coverage 0..1 and the tip fraction in `tip`.
float grass_blade_layer(vec2 p, float cellSize, float maxLen, float width,
                        float seed, out float tip)
{
    vec2 g = p / cellSize;
    vec2 n = floor(g);
    float cover = 0.0;
    tip = 0.0;
    for (int y = -2; y <= 2; y++)
    {
        for (int x = -2; x <= 2; x++)
        {
            vec2 id = n + vec2(float(x), float(y));
            vec2 r1 = hash22(id + seed);
            vec2 r2 = hash22(id + seed + vec2(19.7, 7.3));
            vec2 center = (id + vec2(0.15, 0.15) + r1 * 0.70) * cellSize;
            float ang = r2.x * TWO_PI;
            float len = maxLen * (0.45 + 0.55 * r2.y);
            vec2 dir = vec2(cos(ang), sin(ang));
            vec2 sideDir = vec2(-dir.y, dir.x);
            vec2 rel = p - center;
            float t = dot(rel, dir);
            if (t > 0.0 && t < len)
            {
                float bend = 0.22 * (t * t / max(len, 1e-4));
                float side = dot(rel, sideDir) - bend;
                float w = width * (1.0 - 0.65 * t / len) * (0.70 + 0.60 * r1.x);
                float m = 1.0 - smoothstep(w * 0.25, w, abs(side));
                cover = max(cover, m);
                tip = max(tip, m * smoothstep(0.55, 0.95, t / len));
            }
        }
    }
    return cover;
}

Surface surface_grass(vec2 p, float aa)
{
    Surface s;

    vec2 warp = vec2(fbm_aa(p + vec2(11.3, 4.7), 2.0, 3, aa),
                     fbm_aa(p + vec2(3.9, 17.2), 2.0, 3, aa)) - 0.5;
    vec2 q = p + warp * 0.22;

    float clump = fbm_aa(q, 1.2, 4, aa);
    float smallClump = fbm_aa(q + 7.3, 5.0, 4, aa);
    float dry = fbm_aa(q + 21.7, 0.8, 3, aa);

    // A turf clump is ~19 cm here: it carries the light/shadow structure that
    // individual blades are too thin to resolve at ground level.
    VoronoiResult tuft = voronoi2(q * 7.0 + vec2(2.3, 8.1));
    float tuftDome = 1.0 - smoothstep(0.10, 0.78, tuft.f1);
    float tuftId = hash21(tuft.cell + 3.9);
    VoronoiResult bigTuft = voronoi2(q * 3.0 + vec2(5.1, 2.7));
    float bigDome = 1.0 - smoothstep(0.10, 0.85, bigTuft.f1);
    float bigId = hash21(bigTuft.cell + 8.0);
    float density = 0.45 + 0.55 * tuftDome;
    density *= 0.82 + 0.18 * bigDome;
    density *= 0.80 + 0.20 * smallClump;

    float tipA;
    float tipB;
    float tipC;
    float bladeA = grass_blade_layer(q, 0.070, 0.120, 0.0075, 3.1, tipA);
    float bladeB = grass_blade_layer(q + 0.031, 0.055, 0.095, 0.0055, 11.7, tipB);
    float bladeC = grass_blade_layer(q + 0.017, 0.042, 0.072, 0.0040, 23.3, tipC);
    float blade = clamp(bladeA * density + bladeB * density * 0.85 + bladeC * density * 0.65, 0.0, 1.0);
    float tip = max(tipA, max(tipB, tipC)) * density;

    float fuzz = vnoise(rotate2(q, 0.8) * vec2(35.0, 110.0));
    float fuzzLine = smoothstep(0.80, 0.98, 1.0 - abs(2.0 * fuzz - 1.0));
    fuzzLine *= aa_fade(110.0, aa) * detail * 0.55;

    float thatch = smoothstep(0.88, 0.985, vnoise(rotate2(q, 0.2) * vec2(5.0, 70.0)));
    thatch *= aa_fade(70.0, aa) * 0.70;

    // Sparse broadleaf weeds and a few seed heads break the turf monotony.
    vec2 lc = floor(p * 7.0);
    vec2 lp = fract(p * 7.0) - (0.25 + 0.50 * hash22(lc + 5.0));
    vec2 lr = rotate2(lp, hash21(lc + 7.7) * TWO_PI);
    float clover = 1.0 - smoothstep(0.070, 0.120, length(lr * vec2(1.0, 2.3)));
    clover *= step(0.80, hash21(lc + 11.0));
    float cloverEdge = clover * smoothstep(0.02, 0.09, length(lr * vec2(1.0, 2.3)));

    vec2 fc = floor(p * 4.0);
    vec2 fp = fract(p * 4.0) - (0.20 + 0.60 * hash22(fc + 3.0));
    float flower = 1.0 - smoothstep(0.030, 0.050, length(fp));
    flower *= step(0.90, hash21(fc + 9.0));
    float flowerCore = 1.0 - smoothstep(0.010, 0.022, length(fp));

    float soilMask = smoothstep(0.64, 0.82, fbm_aa(q + 31.0, 2.4, 4, aa));
    soilMask *= (1.0 - 0.85 * clamp(blade + fuzzLine, 0.0, 1.0)) * (1.0 - 0.60 * tuftDome);
    float pebble = smoothstep(0.88, 0.98, vnoise(q * 38.0 + 5.0));
    pebble *= aa_fade(38.0, aa) * soilMask;

    float h = 0.0018 + 0.010 * tuftDome + 0.012 * bigDome + 0.004 * clump + 0.004 * smallClump;
    h += 0.0055 * blade + 0.0018 * fuzzLine + 0.0015 * soilMask + 0.0012 * thatch;
    h += 0.0040 * clover + 0.0030 * flower;

    vec3 shadowCol = vec3(0.035, 0.055, 0.018);
    vec3 darkCol = vec3(0.090, 0.130, 0.034);
    vec3 midCol = vec3(0.160, 0.225, 0.062);
    vec3 freshCol = vec3(0.250, 0.330, 0.088);
    vec3 tipCol = vec3(0.365, 0.430, 0.135);
    vec3 dryCol = vec3(0.420, 0.385, 0.160);

    float tone = clamp(0.45 * clump + 0.30 * smallClump + 0.25 * tuftId, 0.0, 1.0);
    vec3 albedo = mix(darkCol, midCol, smoothstep(0.18, 0.72, tone));
    albedo = mix(albedo, freshCol, smoothstep(0.45, 0.82, smallClump) * 0.55);
    albedo = mix(albedo, shadowCol, (1.0 - smoothstep(0.15, 0.70, density)) * 0.35);
    albedo = mix(albedo, freshCol, blade * 0.70 + fuzzLine * 0.30);
    float dryPatch = smoothstep(0.50, 0.80, dry + 0.15 * fbm_aa(p + 5.0, 0.45, 3, aa));
    albedo = mix(albedo, tipCol, tip * 0.55);
    albedo = mix(albedo, dryCol, dryPatch * (0.60 - 0.30 * blade));
    albedo = mix(albedo, vec3(0.300, 0.260, 0.110), dryPatch * 0.18);
    albedo = mix(albedo, vec3(0.185, 0.130, 0.075), soilMask * 0.55);
    albedo = mix(albedo, vec3(0.32, 0.30, 0.25), pebble * 0.50);
    albedo = mix(albedo, vec3(0.46, 0.42, 0.20), thatch * 0.22);
    albedo = mix(albedo, vec3(0.175, 0.245, 0.060), clover * 0.65);
    albedo = mix(albedo, vec3(0.235, 0.310, 0.075), cloverEdge * 0.35);
    albedo = mix(albedo, mix(freshCol, dryCol, bigId), bigDome * 0.16);
    albedo = mix(albedo, vec3(0.720, 0.700, 0.500), flower * 0.90);
    albedo = mix(albedo, vec3(0.520, 0.400, 0.100), flowerCore * 0.80);

    s.albedo = albedo;
    s.height = h;
    s.ao = mix(0.42, 1.0, clamp(0.20 + 0.55 * density + 0.20 * blade + 0.15 * smallClump, 0.0, 1.0));
    s.ao *= 0.86 + 0.14 * clump;
    s.ao *= 1.0 - 0.10 * clover;
    s.spec = 0.012 + 0.018 * blade + 0.010 * tip + 0.020 * clover;
    s.gloss = 0.30;
    s.roughness = 0.92;
    s.metallic = 0.0;
    s.f0 = 0.018;
    s.wet = 0.0;
    return s;
}

Surface surface_dirt(vec2 p, float aa)
{
    Surface s;

    vec2 warp = vec2(fbm_aa(p + vec2(2.0, 4.0), 1.9, 4, aa),
                     fbm_aa(p + vec2(9.0, 1.0), 1.9, 4, aa)) - 0.5;
    vec2 q = p + warp * 0.16;

    float n1 = fbm_aa(q, 2.4, 5, aa);
    float n2 = fbm_aa(q + 5.5, 7.5, 4, aa);
    float n3 = fbm_aa(q + 12.0, 20.0, 4, aa) * aa_fade(20.0, aa) * detail;
    float n4 = fbm_aa(q + 19.0, 48.0, 4, aa) * aa_fade(48.0, aa) * detail;
    float n5 = fbm_aa(q + 27.0, 90.0, 2, aa) * aa_fade(90.0, aa) * detail;

    // Irregular clod ridges from warped value-noise, not a Voronoi crust.
    float clodRidge = 1.0 - abs(2.0 * fbm_aa(q + 29.0, 11.0, 4, aa) - 1.0);
    float clodRidge2 = 1.0 - abs(2.0 * fbm_aa(q + 37.0, 25.0, 3, aa) - 1.0);
    float clodMask = smoothstep(0.30, 0.72, fbm_aa(q + 43.0, 2.6, 3, aa));
    float clod = clamp(clodRidge * (0.55 + 0.45 * clodMask) + 0.35 * clodRidge2, 0.0, 1.0);
    VoronoiResult bumpV = voronoi2(q * 7.5 + 41.0);
    float bumpDome = 1.0 - smoothstep(0.0, 0.58, bumpV.f1);
    float bumpPick = step(0.72, hash21(bumpV.cell + 77.0));
    float bump = bumpDome * bumpPick;
    float bumpId = hash21(bumpV.cell + 91.0);

    float crack = smoothstep(0.940, 0.998, ridged_fbm_aa(q + 4.0, 4.5, 3, aa));
    float crackFine = smoothstep(0.960, 0.999, ridged_fbm_aa(q + 17.0, 13.0, 2, aa)) * 0.50;
    float crevice = clamp(crack + crackFine, 0.0, 1.0);

    VoronoiResult stoneV = voronoi2(q * 17.0 + 27.0);
    float sr = 0.18 + 0.14 * hash21(stoneV.cell + 1.3);
    float stone = (1.0 - smoothstep(sr * 0.55, sr, stoneV.f1)) * aa_fade(17.0, aa);
    stone *= step(0.93, hash21(stoneV.cell + 19.0));
    VoronoiResult bigStoneV = voronoi2(q * 7.0 + 19.0);
    float bigStone = (1.0 - smoothstep(0.12, 0.19, bigStoneV.f1)) * aa_fade(7.0, aa);
    bigStone *= step(0.95, hash21(bigStoneV.cell + 5.0));

    float strawN = vnoise(rotate2(q, 0.40) * vec2(7.0, 72.0));
    float straw = smoothstep(0.91, 0.988, strawN) * aa_fade(72.0, aa) * 0.85 * detail;

    float h = 0.004 + 0.012 * n1 + 0.010 * n2 + 0.007 * n3 + 0.003 * n4 + 0.0010 * n5;
    h += 0.022 * clodRidge * (0.50 + 0.50 * clodMask) + 0.010 * clodRidge2;
    h += 0.020 * bump;
    h -= 0.006 * crevice;
    h += 0.012 * stone + 0.025 * bigStone + 0.0015 * straw;

    float moist = smoothstep(0.52, 0.78, fbm_aa(p + 6.0, 0.9, 4, aa) + moisture_bias);
    vec3 paleCol = vec3(0.500, 0.405, 0.265);
    vec3 dryCol = vec3(0.375, 0.290, 0.180);
    vec3 midCol = vec3(0.230, 0.160, 0.090);
    vec3 darkCol = vec3(0.100, 0.070, 0.040);
    vec3 stoneCol = vec3(0.320, 0.300, 0.260);

    float patch = fbm_aa(p + 3.0, 0.65, 3, aa);
    float tone = clamp(0.30 * n1 + 0.25 * n2 + 0.20 * n3 + 0.10 * n4 + 0.15 * patch, 0.0, 1.0);
    vec3 albedo = mix(midCol, dryCol, smoothstep(0.26, 0.78, tone));
    albedo = mix(albedo, paleCol, smoothstep(0.66, 0.90, patch) * 0.50);
    albedo = mix(albedo, darkCol, smoothstep(0.58, 0.82, fbm_aa(p + 18.0, 1.3, 3, aa) + moisture_bias) * 0.35);
    albedo *= 0.80 + 0.32 * clod;
    albedo *= 0.94 + 0.12 * n4;
    albedo = mix(albedo, vec3(0.300, 0.260, 0.190), n3 * 0.18);
    albedo = mix(albedo, paleCol, smoothstep(0.62, 0.90, n2) * 0.20);
    albedo = mix(albedo, mix(dryCol, paleCol, bumpId), bump * 0.40);
    albedo = mix(albedo, stoneCol, stone * 0.85);
    albedo = mix(albedo, stoneCol * 1.18, stone * smoothstep(0.45, 0.8, vnoise(stoneV.cell * 4.1)) * 0.35);
    albedo = mix(albedo, vec3(0.300, 0.285, 0.255), bigStone * 0.90);
    albedo = mix(albedo, stoneCol * 1.20, bigStone * smoothstep(0.35, 0.75, vnoise(bigStoneV.cell * 2.3)) * 0.30);
    albedo = mix(albedo, vec3(0.045, 0.032, 0.022), crevice * 0.30);
    albedo = mix(albedo, vec3(0.430, 0.360, 0.210), straw * 0.50);
    albedo = mix(albedo, darkCol * 1.05, moist * 0.28);
    albedo *= 0.92 + 0.12 * n4 + 0.04 * n5;

    s.albedo = albedo;
    s.height = h;
    s.ao = clamp(0.48 + 0.38 * (0.5 + 0.5 * n1) + 0.16 * clod + 0.07 * stone - 0.20 * crevice - 0.06 * straw, 0.34, 1.0);
    s.ao *= 1.0 - 0.20 * stone - 0.26 * bigStone;
    s.ao *= 1.0 - 0.12 * bump;
    s.ao *= 0.96 + 0.04 * n3;
    s.spec = 0.004 + moist * 0.045 + bigStone * 0.015;
    s.gloss = 0.14 + moist * 0.20;
    s.roughness = 0.88;
    s.metallic = 0.0;
    s.f0 = 0.020;
    s.wet = moist;
    return s;
}

Surface surface_sand(vec2 p, float aa)
{
    Surface s;

    vec2 warp = vec2(fbm_aa(p + vec2(4.0, 1.0), 0.7, 3, aa),
                     fbm_aa(p + vec2(14.0, 8.0), 0.7, 3, aa)) - 0.5;
    vec2 q = p + warp * 0.30;

    float low = fbm_aa(q, 1.4, 4, aa);
    float ripplePhase = q.x * 7.5 + q.y * 2.8 + fbm_aa(q, 2.2, 3, aa) * 2.4;
    float ripple = 0.5 + 0.5 * cos(ripplePhase * TWO_PI);
    float crossPhase = q.y * 4.5 - q.x * 2.0 + fbm_aa(q + 7.0, 1.8, 2, aa) * 2.0;
    float crossRipple = 0.5 + 0.5 * cos(crossPhase * TWO_PI);
    float finePhase = q.x * 23.0 - q.y * 9.0 + fbm_aa(q + 2.0, 3.0, 2, aa) * 2.0;
    float fineRipple = 0.5 + 0.5 * cos(finePhase * TWO_PI);

    float grain = vnoise(p * 78.0) * aa_fade(78.0, aa);
    float grainFine = vnoise(p * 135.0) * aa_fade(135.0, aa) * detail;
    float micro = vnoise(p * 210.0) * aa_fade(210.0, aa) * detail;

    float h = 0.0020 + 0.0050 * (0.35 + 0.65 * ripple);
    h += 0.0022 * crossRipple + 0.0010 * fineRipple;
    h += 0.0018 * grain + 0.0010 * grainFine + 0.0005 * micro;

    VoronoiResult pv = voronoi2(p * 30.0 + 3.0);
    float shell = (1.0 - smoothstep(0.10, 0.17, pv.f1)) * aa_fade(30.0, aa);
    shell *= step(0.93, hash21(pv.cell + 9.0));
    h += 0.0025 * shell;

    float wet = smoothstep(0.52, 0.76, fbm_aa(p + 3.0, 0.8, 3, aa) + moisture_bias);

    float tone = clamp(0.48 * low + 0.30 * fbm_aa(q + 11.0, 5.0, 3, aa) + 0.14 * ripple + 0.08 * fbm_aa(q + 3.0, 13.0, 3, aa), 0.0, 1.0);
    vec3 albedo = mix(vec3(0.465, 0.395, 0.280), vec3(0.665, 0.590, 0.435), smoothstep(0.22, 0.82, tone));
    albedo = mix(albedo, vec3(0.575, 0.485, 0.345), smoothstep(0.55, 0.82, fbm_aa(q + 19.0, 1.1, 3, aa)) * 0.35);
    albedo = mix(albedo, vec3(0.340, 0.285, 0.195), wet * 0.55);
    albedo *= 0.90 + 0.18 * grain + 0.06 * grainFine;
    albedo = mix(albedo, vec3(0.300, 0.270, 0.230), shell * 0.70);
    float darkGrain = smoothstep(0.965, 0.998, hash21(floor(p * 90.0) + 4.0)) * aa_fade(90.0, aa);
    albedo = mix(albedo, vec3(0.250, 0.205, 0.155), darkGrain * 0.22);
    albedo = mix(albedo, vec3(0.860, 0.800, 0.655), smoothstep(0.990, 0.999, hash21(floor(p * 150.0) + 8.0)) * aa_fade(150.0, aa) * 0.45);

    float glint = step(0.987, hash21(floor(p * 120.0) + 13.0)) * aa_fade(120.0, aa);

    s.albedo = albedo;
    s.height = h;
    s.ao = 0.80 + 0.20 * ripple;
    s.spec = 0.020 + wet * 0.200 + glint * 0.70;
    s.gloss = clamp(0.35 + wet * 0.45 + glint * 0.40, 0.0, 1.0);
    s.roughness = 0.62;
    s.metallic = 0.0;
    s.f0 = 0.035;
    s.wet = wet;
    return s;
}

Surface surface_cobble(vec2 p, float aa)
{
    Surface s;

    vec2 warpBig = vec2(fbm_aa(p + vec2(3.0, 7.0), 1.2, 4, aa),
                        fbm_aa(p + vec2(8.0, 2.0), 1.2, 4, aa)) - 0.5;
    vec2 warpFine = vec2(fbm_aa(p + vec2(21.0, 4.0), 5.0, 3, aa),
                         fbm_aa(p + vec2(2.0, 19.0), 5.0, 3, aa)) - 0.5;
    vec2 q = p + warpBig * 0.16 + warpFine * 0.035;

    float scale = 6.9;
    VoronoiResult v = voronoi2(q * scale + vec2(4.7, 2.3));
    float edge = v.f2 - v.f1;
    float id = hash21(v.cell + 11.3);
    float id2 = hash21(v.cell + 41.9);
    float joint = 0.012 + 0.045 * id2;
    float border = smoothstep(joint, joint + 0.085, edge);
    float dome = 1.0 - smoothstep(0.0, 0.62, v.f1);
    float dome2 = 1.0 - smoothstep(0.0, 0.86, v.f1);

    // The stone top is fairly flat and the bevel is tight. Colour is darkened
    // near the rim as well, so joints read as dirt rather than bright outlines.
    float rim = smoothstep(0.0, 0.26, edge);
    float stoneH = border * (0.008 + 0.016 * dome + 0.005 * dome2);
    vec2 grainQ = rotate2(q, 0.55 + 0.40 * id) * (34.0 + 12.0 * id2);
    float grain = vnoise(grainQ + id * 17.0) * aa_fade(40.0, aa);
    float grainFine = vnoise(rotate2(q, 1.1) * 73.0 + id * 3.0) * aa_fade(73.0, aa) * detail;
    float chip = smoothstep(0.93, 0.995, 1.0 - abs(2.0 * vnoise(rotate2(q, 1.2) * 23.0 + id * 7.0) - 1.0));
    chip *= border * aa_fade(23.0, aa);
    stoneH -= chip * 0.004;
    stoneH += 0.0015 * grain + 0.0008 * grainFine;

    VoronoiResult gritV = voronoi2(q * 29.0 + 5.0);
    float grit = (1.0 - smoothstep(0.06, 0.16, gritV.f1)) * (1.0 - border) * aa_fade(29.0, aa);
    grit *= step(0.35, hash21(gritV.cell + 2.7));

    // A second, larger stone layer pokes through some joints so the pavement
    // is not one uniform cobble size.
    VoronoiResult bigV = voronoi2(q * 3.35 + vec2(9.0, 1.0));
    float bigEdge = bigV.f2 - bigV.f1;
    float bigBorder = smoothstep(0.006, 0.10, bigEdge);
    float bigDome = 1.0 - smoothstep(0.0, 0.70, bigV.f1);
    float bigPick = step(0.70, hash21(bigV.cell + 31.0));
    float bigH = bigBorder * bigDome * 0.012 * bigPick;

    float h = max(stoneH, stoneH * 0.35 + bigH);
    h += grit * 0.003;
    h += 0.0018 * fbm_aa(q, 6.0, 3, aa) * (1.0 - border);
    h = max(h, 0.0005);

    float wet = smoothstep(0.52, 0.78, fbm_aa(p + 2.0, 0.85, 4, aa) + moisture_bias);
    float moistureN = fbm_aa(p + 9.0, 1.6, 4, aa);
    float mossPatch = smoothstep(0.57, 0.78, fbm_aa(p + 31.0, 2.2, 3, aa));
    float moss = smoothstep(0.52, 0.74, moistureN);
    moss *= (1.0 - border) * 0.95 + border * (1.0 - dome) * 0.20;
    moss *= mossPatch;
    moss = clamp(moss * (1.0 - 0.40 * wet), 0.0, 1.0);

    vec3 stoneCool = vec3(0.315, 0.330, 0.330);
    vec3 stoneBlue = vec3(0.290, 0.315, 0.335);
    vec3 stoneWarm = vec3(0.505, 0.470, 0.395);
    vec3 stoneBrown = vec3(0.430, 0.355, 0.270);
    vec3 albedo = mix(stoneCool, stoneWarm, id);
    albedo = mix(albedo, stoneBlue, smoothstep(0.55, 0.85, id2) * 0.35);
    albedo = mix(albedo, stoneBrown, smoothstep(0.60, 0.90, id2) * 0.40);
    albedo *= 0.82 + 0.30 * id;
    albedo *= 0.90 + 0.20 * grain;
    albedo *= 0.96 + 0.08 * grainFine;
    albedo = mix(albedo, albedo * 1.10 + vec3(0.012), dome * 0.20);
    albedo *= mix(0.65, 1.0, rim);
    albedo = mix(albedo, vec3(0.300, 0.275, 0.230), grit * 0.60);
    albedo = mix(albedo, vec3(0.200, 0.180, 0.140), (1.0 - border) * 0.80);
    albedo = mix(albedo, vec3(0.130, 0.165, 0.055), moss * 0.90);
    albedo = mix(albedo, albedo * 0.52, wet * 0.50);
    albedo = mix(albedo, vec3(0.055, 0.050, 0.040), chip * 0.35);

    s.albedo = albedo;
    s.height = h;
    s.ao = clamp(0.54 + 0.46 * border * (0.55 + 0.45 * dome) - 0.10 * chip, 0.42, 1.0);
    s.ao *= 0.88 + 0.12 * grit;
    s.ao *= 1.0 - 0.20 * moss;
    s.spec = 0.010 + 0.024 * dome * border + wet * 0.200 * border + grit * 0.012;
    s.gloss = clamp(0.18 + wet * 0.55, 0.0, 1.0);
    s.roughness = 0.48;
    s.metallic = 0.0;
    s.f0 = 0.045;
    s.wet = wet;
    return s;
}

Surface surface_farm(vec2 p, float aa)
{
    Surface s;

    vec2 warp = vec2(fbm_aa(p + vec2(3.1, 8.0), 1.0, 3, aa),
                     fbm_aa(p + vec2(8.2, 1.0), 1.0, 3, aa)) - 0.5;
    vec2 q = p + warp * 0.16;

    float rowSpacing = 0.54;
    float rowCoord = q.y + 0.06 * sin(q.x * 1.7) + 0.055 * fbm_aa(q + 4.0, 1.3, 3, aa);
    float phase = rowCoord / rowSpacing;
    float ridge = 0.5 + 0.5 * cos(phase * TWO_PI);
    ridge = smoothstep(0.18, 0.88, ridge);
    ridge = pow(clamp(ridge, 0.0, 1.0), 0.70);
    float furrow = 1.0 - ridge;

    float clod = fbm_aa(vec2(q.x * 2.8, q.y * 18.0), 1.0, 4, aa);
    float clod2 = fbm_aa(vec2(q.x * 6.5, q.y * 40.0), 1.0, 3, aa);
    float clod3 = fbm_aa(q + 12.0, 18.0, 3, aa) * aa_fade(18.0, aa) * detail;
    float crumb = fbm_aa(q + 27.0, 32.0, 3, aa) * aa_fade(32.0, aa) * detail;
    float grainFarm = fbm_aa(vec2(q.x * 30.0, q.y * 60.0), 1.0, 3, aa) * aa_fade(60.0, aa) * detail;
    float soilN = fbm_aa(vec2(q.x * 3.0, q.y * 9.0), 8.0, 4, aa);
    float soilN2 = fbm_aa(vec2(q.x * 7.0, q.y * 20.0), 8.0, 3, aa) * aa_fade(40.0, aa) * detail;
    float soilRidge = 1.0 - abs(2.0 * fbm_aa(vec2(q.x * 2.0, q.y * 10.0), 14.0, 4, aa) - 1.0);
    float soilLump = soilRidge * (0.50 + 0.50 * soilN);
    float soilCrack = smoothstep(0.950, 0.999, ridged_fbm_aa(q + 5.0, 6.0, 3, aa));
    float soilId = hash21(floor(vec2(q.x * 3.0, q.y * 9.0)) + 17.0);
    VoronoiResult farmBumpV = voronoi2(vec2(q.x * 0.9, q.y * 1.1) * 9.0 + 37.0);
    float farmBumpDome = 1.0 - smoothstep(0.0, 0.58, farmBumpV.f1);
    float farmBumpPick = step(0.72, hash21(farmBumpV.cell + 13.0));
    float farmBump = farmBumpDome * farmBumpPick;
    float clodH = 0.012 * clod + 0.007 * clod2 + 0.004 * clod3 + 0.003 * crumb;
    clodH += 0.012 * soilLump + 0.005 * soilN2 + 0.003 * grainFarm - 0.006 * soilCrack;
    clodH += 0.014 * farmBump;

    // Crop clumps sit on the ridge centre (nearest integer row phase).
    float rowIndex = floor(phase + 0.5);
    float clumpSpacing = 0.090;
    vec2 clumpCell = vec2(floor(q.x / clumpSpacing), rowIndex);
    vec2 jit = hash22(clumpCell);
    float dx = (fract(q.x / clumpSpacing) - (0.22 + 0.56 * jit.x)) * clumpSpacing;
    float rowDist = abs(fract(phase + 0.5) - 0.5) * rowSpacing;
    float r = length(vec2(dx, rowDist * 1.6));
    float keep = step(0.02, hash21(clumpCell + 7.3)) * smoothstep(0.08, 0.40, ridge);
    float clumpBase = 1.0 - smoothstep(0.040, 0.090, r);

    // Four overlapping oval leaves per plant, each with its own length,
    // width, offset and angle. Far less decal-like than radial spokes.
    vec2 plantRel = vec2(dx, rowDist);
    float ang = atan(plantRel.y, plantRel.x);
    float plantTone = hash21(clumpCell + 13.0);
    float leaves = 0.0;
    float leafTip = 0.0;
    for (int l = 0; l < 8; l++)
    {
        vec2 off = (hash22(clumpCell + vec2(float(l) * 7.1, 3.2)) - 0.5) * vec2(0.090, 0.055);
        vec2 lr = rotate2(plantRel - off, jit.x * TWO_PI + float(l) * 1.37 + jit.y * 0.9);
        float leafLen = 0.045 + 0.045 * hash21(clumpCell + float(l) * 9.1 + 1.0);
        float leafW = 0.022 + 0.018 * hash21(clumpCell + float(l) * 5.3 + 7.0);
        float d = length(vec2(lr.x / leafLen, lr.y / leafW));
        d *= 1.0 + 0.16 * (vnoise(lr * 140.0 + jit * 7.0) - 0.5);
        float m = 1.0 - smoothstep(0.70, 1.05, d);
        m *= 0.78 + 0.22 * vnoise(lr * 190.0 + jit * 5.0);
        m *= smoothstep(0.0, 0.22, lr.x / leafLen);
        leaves = max(leaves, m);
        leafTip = max(leafTip, m * smoothstep(0.50, 1.0, lr.x / leafLen));
    }
    float clump = max(clumpBase * 0.35, leaves) * keep;
    clump *= 0.68 + 0.32 * smoothstep(0.28, 0.72, vnoise(plantRel * 150.0 + jit * 11.0));

    // A second, offset layer fills the row with younger plants.
    vec2 clumpCell2 = vec2(floor(q.x / 0.070 + 0.5), rowIndex);
    vec2 jit2 = hash22(clumpCell2 + 9.0);
    float dx2 = (fract(q.x / 0.070 + 0.5) - (0.25 + 0.50 * jit2.x)) * 0.070;
    float r2 = length(vec2(dx2, rowDist * 1.8));
    float clump2 = (1.0 - smoothstep(0.030, 0.075, r2)) * step(0.15, hash21(clumpCell2 + 3.0));
    clump2 *= 0.55 + 0.45 * smoothstep(0.3, 0.7, vnoise(vec2(dx2, rowDist) * 220.0 + jit2 * 5.0));
    clump2 *= smoothstep(0.25, 0.65, ridge) * 0.90;

    float strawN = vnoise(rotate2(q, 0.15) * vec2(6.0, 62.0));
    float straw = smoothstep(0.90, 0.99, strawN) * aa_fade(62.0, aa) * ridge;

    float cropMask = smoothstep(0.25, 0.68, ridge) * smoothstep(0.30, 0.65, fbm_aa(q + 15.0, 3.0, 3, aa));
    float cropCanopy = smoothstep(0.10, 0.42, ridge) * smoothstep(0.28, 0.66, fbm_aa(q + 33.0, 9.0, 3, aa));
    float cropTip = leafTip * keep;

    float h = 0.002 + 0.085 * ridge + clodH + 0.045 * clump + 0.018 * clump2;
    h += 0.012 * cropTip + 0.014 * cropCanopy + 0.0015 * straw;

    vec3 soilDry = vec3(0.355, 0.270, 0.165);
    vec3 soilMid = vec3(0.220, 0.150, 0.080);
    vec3 soilWet = vec3(0.095, 0.062, 0.033);
    vec3 cropDark = vec3(0.045, 0.075, 0.018);
    vec3 cropMid = vec3(0.120, 0.185, 0.040);
    vec3 cropLight = vec3(0.240, 0.300, 0.075);

    float tone = clamp(0.45 * clod + 0.35 * clod2 + 0.20 * clod3, 0.0, 1.0);
    vec3 albedo = mix(soilMid, soilDry, smoothstep(0.25, 0.78, tone));
    albedo = mix(albedo, soilWet, smoothstep(0.50, 0.80, fbm_aa(p, 0.9, 3, aa) + moisture_bias) * 0.45);
    albedo *= 0.90 + 0.20 * ridge;
    albedo = mix(albedo, albedo * 0.76, furrow * 0.38);
    albedo = mix(albedo, cropDark, (clump + clump2) * (0.35 + 0.25 * plantTone));
    albedo = mix(albedo, cropMid, (clump + clump2) * (0.55 + 0.25 * plantTone));
    float leafGlint = smoothstep(0.62, 0.92, vnoise(vec2(ang * 4.0, r * 180.0) + jit * 17.0));
    albedo = mix(albedo, cropLight, clamp(clump * (0.25 + 0.60 * leafGlint) * 0.65 + cropTip * 0.30, 0.0, 1.0));
    albedo = mix(albedo, vec3(0.085, 0.130, 0.032), cropCanopy * 0.68);
    albedo = mix(albedo, vec3(0.450, 0.380, 0.200), straw * 0.55);
    albedo = mix(albedo, vec3(0.120, 0.175, 0.050), cropMask * 0.28);
    albedo *= 0.94 + 0.10 * grainFarm;
    albedo *= 0.92 + 0.14 * crumb;
    albedo *= 0.90 + 0.18 * soilLump;
    albedo *= 0.94 + 0.10 * grainFarm;
    albedo = mix(albedo, soilDry * 0.9, soilN * soilId * 0.14);
    albedo = mix(albedo, soilDry, farmBump * 0.35);
    albedo = mix(albedo, soilWet * 0.75, soilCrack * 0.35);

    s.albedo = albedo;
    s.height = h;
    s.ao = clamp(0.36 + 0.60 * ridge - 0.12 * (clump + clump2) + 0.10 * clod, 0.24, 1.0);
    s.ao *= 0.86 + 0.14 * clod2;
    s.ao *= 0.94 + 0.06 * crumb;
    s.ao *= 1.0 - 0.12 * farmBump;
    s.ao *= 1.0 - 0.20 * soilCrack;
    float wetSoil = smoothstep(0.50, 0.80, fbm_aa(p, 0.9, 3, aa) + moisture_bias);
    s.spec = 0.010 + 0.100 * furrow * wetSoil + (clump + clump2) * 0.030;
    s.gloss = 0.18 + furrow * 0.28;
    s.roughness = 0.86;
    s.metallic = 0.0;
    s.f0 = 0.022;
    s.wet = wetSoil;
    return s;
}

Surface surface_rock(vec2 p, float aa)
{
    Surface s;

    vec2 warp = vec2(fbm_aa(p + vec2(1.0, 4.0), 1.1, 4, aa),
                     fbm_aa(p + vec2(7.0, 1.0), 1.1, 4, aa)) - 0.5;
    vec2 warpFine = vec2(fbm_aa(p + vec2(13.0, 2.0), 5.0, 3, aa),
                         fbm_aa(p + vec2(3.0, 19.0), 5.0, 3, aa)) - 0.5;
    vec2 q = p + warp * 0.55 + warpFine * 0.14;

    float big = fbm_aa(q, 1.0, 4, aa);
    float med = fbm_aa(q + 2.0, 3.0, 4, aa);
    float grain = fbm_aa(q + 19.0, 40.0, 3, aa) * aa_fade(40.0, aa) * detail;
    float micro = fbm_aa(q + 23.0, 90.0, 2, aa) * aa_fade(90.0, aa) * detail;
    float strata = 0.5 + 0.5 * cos(((q.y + q.x * 0.18) * 3.2 + big * 2.0) * TWO_PI);

    // Broad blocks with variable height; joints are narrow and deep. The
    // block tops stay flat so the surface reads as fractured rock rather than
    // as a field of wrinkles.
    VoronoiResult plate = voronoi2(q * 2.6 + 5.0);
    float pe = plate.f2 - plate.f1;
    float plateId = hash21(plate.cell + 9.0);
    float jointWidth = 0.040 + 0.025 * plateId;
    float plateBorder = smoothstep(0.002, jointWidth, pe);
    float plateDome = 1.0 - smoothstep(0.0, 0.85, plate.f1);
    float plateLevel = plateId * 0.100;
    float plateH = plateBorder * plateLevel + plateBorder * plateDome * 0.020;

    float fissure = ridged_fbm_aa(q + 41.0, 2.0, 4, aa);
    float crackA = smoothstep(0.940, 0.998, fissure);
    float crackB = 1.0 - smoothstep(0.002, jointWidth, pe);
    float crack = clamp(crackA * 0.75 + crackB * 0.55, 0.0, 1.0);
    float pit = smoothstep(0.965, 0.999, ridged_fbm_aa(q + 61.0, 18.0, 2, aa));
    pit *= aa_fade(18.0, aa) * 0.7;

    float h = 0.004 + 0.055 * big + 0.020 * med;
    h += plateH;
    h += 0.009 * grain + 0.003 * micro;
    h -= 0.030 * crack + 0.003 * pit;
    h = max(h, 0.0);

    float wet = smoothstep(0.55, 0.80, fbm_aa(p + 3.0, 0.8, 4, aa) + moisture_bias);
    float mossNoise = fbm_aa(p + 17.0, 1.7, 4, aa);
    float mossPatch = smoothstep(0.40, 0.64, fbm_aa(p + 41.0, 1.1, 3, aa));
    float moss = mossPatch * (0.20 + 0.80 * crack) * (0.45 + 0.55 * mossNoise);
    moss += 0.22 * wet * (1.0 - smoothstep(0.25, 0.60, big));
    moss += 0.25 * mossPatch * (1.0 - smoothstep(0.20, 0.60, plateDome)) * smoothstep(0.38, 0.64, mossNoise);
    moss *= 0.65 + 0.35 * (1.0 - strata);
    moss *= 0.82 + 0.18 * vnoise(p * 60.0);
    moss = clamp(moss, 0.0, 1.0);

    float tone = clamp(0.32 * big + 0.28 * med + 0.28 * plateId + 0.12 * strata, 0.0, 1.0);
    vec3 cool = vec3(0.275, 0.295, 0.305);
    vec3 warm = vec3(0.465, 0.435, 0.385);
    vec3 pale = vec3(0.565, 0.545, 0.495);
    vec3 albedo = mix(cool, warm, smoothstep(0.15, 0.85, tone));
    albedo = mix(albedo, pale, smoothstep(0.55, 0.88, plateId) * 0.40);
    albedo = mix(albedo, cool * 0.78, (1.0 - strata) * 0.10);
    float iron = smoothstep(0.55, 0.80, fbm_aa(q + 9.0, 0.8, 3, aa)) * smoothstep(0.40, 0.80, med);
    albedo = mix(albedo, vec3(0.375, 0.230, 0.115), iron * 0.40);
    float darkMineral = smoothstep(0.70, 0.94, fbm_aa(q * vec2(0.6, 3.5), 1.5, 3, aa));
    albedo = mix(albedo, vec3(0.075, 0.080, 0.075), darkMineral * 0.45);
    albedo *= 0.78 + 0.28 * clamp(0.5 + 0.5 * med + 0.5 * grain, 0.0, 1.0);
    albedo = mix(albedo, vec3(0.035, 0.034, 0.032), crack * 0.85);
    albedo = mix(albedo, vec3(0.080, 0.072, 0.060), pit * 0.50);
    albedo = mix(albedo, pale, smoothstep(0.65, 0.92, plateDome) * 0.08);
    float lichen = smoothstep(0.72, 0.90, fbm_aa(p + 53.0, 2.7, 3, aa));
    lichen *= 1.0 - wet;
    albedo = mix(albedo, vec3(0.470, 0.500, 0.400), lichen * 0.22);

    vec3 mossCol = mix(vec3(0.075, 0.115, 0.028), vec3(0.205, 0.270, 0.060),
                       fbm_aa(p * 20.0, 1.0, 2, aa));
    albedo = mix(albedo, mossCol, moss * 0.95);
    albedo = mix(albedo, mossCol, crack * (0.12 + 0.45 * mossPatch));
    albedo = mix(albedo, albedo * 0.58, wet * 0.35);

    s.albedo = albedo;
    s.height = h;
    s.ao = 1.0 - 0.68 * crack - 0.10 * pit;
    s.ao *= 0.66 + 0.34 * smoothstep(0.0, 0.060, h);
    s.ao *= 1.0 - 0.08 * moss;
    s.spec = 0.015 + wet * 0.110;
    s.gloss = 0.26 + wet * 0.50;
    s.roughness = 0.78;
    s.metallic = 0.0;
    s.f0 = 0.030;
    s.wet = wet;
    return s;
}

Surface surface_at(int id, vec2 p, float aa)
{
    if (id == 0)
    {
        return surface_grass(p, aa);
    }
    if (id == 1)
    {
        return surface_dirt(p, aa);
    }
    if (id == 2)
    {
        return surface_sand(p, aa);
    }
    if (id == 3)
    {
        return surface_cobble(p, aa);
    }
    if (id == 4)
    {
        return surface_farm(p, aa);
    }
    return surface_rock(p, aa);
}

// ---------------------------------------------------------------------------
// Lighting. V is straight up: this is a top-down ground material.
// ---------------------------------------------------------------------------

// Compact Cook-Torrance for a top-down ground plane. V is straight up. The
// per-material roughness/f0 fields keep the old material detail; specular_scale
// and roughness_scale are live tuning multipliers.
vec3 shade_surface(Surface s, vec3 n)
{
    vec3 N = normalize(n);
    vec3 L = normalize(light_direction);
    vec3 V = vec3(0.0, 0.0, 1.0);
    vec3 H = normalize(L + V);

    float NdotL = clamp(dot(N, L), 0.0, 1.0);
    float NdotV = clamp(dot(N, V), 0.0, 1.0);
    float NdotH = clamp(dot(N, H), 0.0, 1.0);
    float VdotH = clamp(dot(V, H), 0.0, 1.0);

    float rough = clamp(s.roughness * roughness_scale, 0.04, 1.0);
    float sunMoon = clamp(sun_moon_brightness, 0.0, 2.0);
    float classic = clamp(classic_light, 0.0, 2.0);
    float a = max(rough * rough, 0.002);
    float a2 = a * a;
    float denom = NdotH * NdotH * (a2 - 1.0) + 1.0;
    float D = a2 / (PI * denom * denom + 1e-5);

    float k = (rough + 1.0) * (rough + 1.0) * 0.125;
    float gv = NdotV / (NdotV * (1.0 - k) + k + 1e-5);
    float gl = NdotL / (NdotL * (1.0 - k) + k + 1e-5);
    float G = gv * gl;

    // s.spec carries the material's glint/wet detail; f0 is the base dielectric
    // reflectance. Both are scaled together by the live specular tuning.
    vec3 F0 = clamp(vec3(s.f0 + s.spec * 0.06) * specular_scale,
        vec3(0.0), vec3(0.25));
    vec3 F = F0 + (vec3(1.0) - F0) * pow(1.0 - VdotH, 5.0);
    vec3 spec = (D * G * F) / max(4.0 * NdotV * NdotL, 0.001);
    spec = min(spec, vec3(8.0));

    vec3 kd = (vec3(1.0) - F) * (1.0 - s.metallic);
    vec3 direct = (kd * s.albedo / PI + spec)
        * light_color * light_energy * NdotL * sunMoon;

    // sun/moon scales direct and ambient; 0% is true 0. classic light scales
    // only ambient. get_light() is applied later by the land wrapper and is a
    // different signal (terrain shadow), so classic is not counted twice.
    float sky = clamp(N.z * 0.5 + 0.5, 0.0, 1.0);
    vec3 ambientLight = mix(ground_color, sky_color, sky)
        * (0.42 + 0.38 * sky) * sunMoon * classic;
    vec3 ambientDiffuse = ambientLight * s.albedo * s.ao;
    vec3 ambientSpecular = mix(sky_color, ground_color, 0.35) * F0
        * (0.15 + 0.55 * (1.0 - rough)) * s.ao;

    vec3 col = ambientDiffuse + ambientSpecular
        + direct * mix(0.60, 1.0, s.ao);

    // Very small pedestal so the darkest crevices never read as pure black.
    col += s.albedo * 0.008;
    return max(col, vec3(0.0));
}
