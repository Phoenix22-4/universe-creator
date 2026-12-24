// Task 38: share the cloud sheet evaluation between the camera sky and standalone material.
#ifndef UC_CLOUDS_INCLUDED
#define UC_CLOUDS_INCLUDED

TEXTURE2D(_UCCloudNoise);
SAMPLER(sampler_UCCloudNoise);

// Published by the lighting driver each frame; all zero by default, which
// leaves every deck's coverage at 0 and the whole pass a pass-through.
// Each deck packs its shape into one float4 and its drift into another:
//   shape = ( coverage01, edgeSharpness, flatten01, stretch )
//   drift = ( scrollU, scrollV, baseAltitudeM, selfShadowDepth )
float4 _UCCloudShape0; float4 _UCCloudDrift0;   // low deck
float4 _UCCloudShape1; float4 _UCCloudDrift1;   // mid deck
float4 _UCCloudShape2; float4 _UCCloudDrift2;   // high deck

float  _UCCloudMetresPerUv;  // world metres one field tile covers; 0 = inert
float4 _UCCloudAmbient;      // rgb = shaded-side sky fill (default black)
float4 _UCCloudLit;          // UC-T08-08: exposed diffuse cloud illumination, separate from the sun disc.
float4 _UCCloudWindAxis;     // xy = actual wind direction, independent of the repeat-wrapped drift.
float4 _UCCloudQuality;      // x = 1..3 layers, y = self-shadow reads enabled.
float4 _UCCloudCutoff;       // low, mid and high thresholds from the baked noise distributions.

// Cumulonimbus draws from the same sheet, only harder: a per-deck flag turns
// the storm shaping on, and one shared pair of terms carries its contrast.
float4 _UCCloudStorm;        // per-deck flag (x=low, y=mid, z=high); 0 = ordinary
float4 _UCCloudStormParams;  // x = sunlit-flank gain, y = base darkness (toward black)

// The field UV for a world XZ, with the deck's wind scroll added and, for a
// stretched genus, the along-wind axis elongated: dividing the component of
// the UV along the wind by the stretch ratio draws round lobes out into
// wind-parallel streaks, which is the cirrus silhouette.
float2 UCCloudFieldUV(float2 worldXZ, float4 shape, float4 drift)
{
    float2 uv = worldXZ / _UCCloudMetresPerUv + drift.xy;
    float stretch = shape.w;
    float2 wind = _UCCloudWindAxis.xy;
    float wlen = length(wind);
    if (stretch > 1.0 && wlen > 1e-5)
    {
        float2 axis = wind / wlen;
        float along = dot(uv, axis);
        uv -= axis * along * (1.0 - 1.0 / stretch);
    }
    return uv;
}

// The field sampled and thresholded into this deck's density at one UV.
// Coverage lowers the threshold; edgeSharpness steepens the cloud/gap
// transition and erodes it with the mid detail channel into cauliflower;
// the wisp channel is folded in for a stretched genus; flatten01 lerps the
// result toward a uniform sheet at the coverage level for a stratus.
float UCCloudDensity(float2 uv, float4 shape, float threshold)
{
    float cover = shape.x;
    float edge  = shape.y;
    float flat  = shape.z;
    float stretch = shape.w;

    float4 f = SAMPLE_TEXTURE2D(_UCCloudNoise, sampler_UCCloudNoise, uv);
    float shapeField = f.r;
    shapeField -= f.g * saturate(edge - 1.0) * 0.25;          // erode edges
    shapeField = lerp(shapeField, max(shapeField, f.b), saturate(stretch - 1.0) * 0.5); // wisps

    float d = saturate(0.5 + (shapeField - threshold) * edge * 12.0);
    d = lerp(d, cover, flat);                                  // flatten toward a deck
    return d;
}

// Sample the prepared decks from a unit world ray and a camera position in metres.
// Returns premultiplied exposed light and opacity for composition over the sky.
float4 UCSampleCloudDecks(float3 dir, float3 camPos, float3 sunDir)
{
    if (_UCCloudMetresPerUv <= 0.0 || dir.y <= 1e-3) return 0.0;

    float2 sunXZ = sunDir.xz;
    float slen = length(sunXZ);
    float2 sunUvDir = slen > 1e-5 ? sunXZ / slen : float2(0, 0);

    // Far to near: the high deck first, the low deck composited over it, so
    // a nearer sheet correctly hides the one behind. Each is a plane the
    // view ray strikes at t = (altitude - eyeHeight) / dir.y.
    float3 accum = 0;
    float  accumA = 0;

    [unroll]
    for (int k = 2; k >= 0; k--)
    {
        if (k >= (int)_UCCloudQuality.x) continue; // UC-T08-08: a phone never pays for the unused upper decks.
        float4 shape = (k == 0) ? _UCCloudShape0 : (k == 1) ? _UCCloudShape1 : _UCCloudShape2;
        float4 drift = (k == 0) ? _UCCloudDrift0 : (k == 1) ? _UCCloudDrift1 : _UCCloudDrift2;
        if (shape.x <= 0.0) continue;

        float t = (drift.z - camPos.y) / dir.y;
        if (t <= 0.0) continue;

        float2 worldXZ = camPos.xz + dir.xz * t;
        float2 uv = UCCloudFieldUV(worldXZ, shape, drift);
        float d = UCCloudDensity(uv, shape, _UCCloudCutoff[k]);
        if (d <= 0.0) continue;

        // Self-shadow: sample the base field one small step toward the sun.
        // If more cloud stands between this point and the sun, this point is
        // shaded - the lit flank to shaded base spread that reads a heap as
        // three-dimensional from a flat sheet with no second light.
        float sunSide = 0.0;
        float depth = drift.w;
        if (_UCCloudQuality.y > 0.5 && depth > 0.0 && slen > 1e-5)
        {
            float2 su = uv + sunUvDir * 0.02;
            float neighbour = SAMPLE_TEXTURE2D(_UCCloudNoise, sampler_UCCloudNoise, su).r;
            float here = SAMPLE_TEXTURE2D(_UCCloudNoise, sampler_UCCloudNoise, uv).r;
            sunSide = saturate((neighbour - here) * depth * 4.0);
        }
        float3 lit = lerp(_UCCloudLit.rgb, _UCCloudAmbient.rgb, sunSide);

        // A cumulonimbus deck is drawn from the same field, harder: its base
        // (the shaded side) is pushed toward black and its sunlit flank gained
        // up, which is the enormous lit-to-shaded contrast a storm really has.
        float storm = (k == 0) ? _UCCloudStorm.x : (k == 1) ? _UCCloudStorm.y : _UCCloudStorm.z;
        if (storm > 0.0)
        {
            float flankGain = max(_UCCloudStormParams.x, 1.0);
            float baseDark  = saturate(_UCCloudStormParams.y);
            float3 dark  = _UCCloudAmbient.rgb * baseDark;
            float3 flank = _UCCloudLit.rgb * flankGain;
            lit = lerp(flank, dark, sunSide);
        }

        // Fade each deck out toward the horizon: a grazing ray skims the
        // sheet edge-on, so the sheet has no business drawing a hard ring.
        float horizonFade = saturate(dir.y * 6.0);
        float a = d * horizonFade;

        // Composite this (nearer) deck over what is already behind it.
        accum = lerp(accum, lit, a);
        accumA = a + accumA * (1.0 - a);
    }

    return float4(accum, accumA);
}
#endif
