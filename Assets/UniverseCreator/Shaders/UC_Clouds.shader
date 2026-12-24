// -----------------------------------------------------------------------------
//  Universe Creator - Module 3: Living World
//
//  File:    UC_Clouds.shader
//  Purpose: The three cloud decks, drawn as domed sheets that sample one baked,
//           seamless noise field rather than a per-pixel volumetric march. Each deck
//           is a horizontal plane at its own altitude; the fragment intersects the
//           view ray with that plane and reads the field at the world point it hits,
//           so the sheet reads as a plane seen in perspective - close overhead, far
//           toward the horizon - instead of a texture painted on a dome. Coverage
//           thresholds the field into cloud and gap, the deck's genus bends that one
//           field into its own silhouette (a cumulus hardens into cauliflower, a
//           stratus flattens to an even sheet, a cirrus stretches along the wind),
//           the wind scrolls the field, and a single sun-side lookup shades a heap
//           from its lit flank to its base. A handful of texture fetches, no march.
//
//  PIPELINE
//  --------
//  URP only. A transparent material on a large camera-locked sky dome, composited
//  over the skybox and occluded by opaque terrain (ZTest LEqual against the depth
//  the scene already wrote, so a ridge hides the cloud behind it). Inert until the
//  lighting driver publishes a non-zero per-deck coverage and the metres-per-UV
//  scale, so an unconfigured scene draws no cloud at all.
// -----------------------------------------------------------------------------

Shader "UniverseCreator/Clouds"
{
    Properties
    {
        [NoScaleOffset] _UCCloudNoise ("Cloud shape field (RGBA: base, detail, wisp)", 2D) = "black" {}
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" }
        Cull Front
        ZWrite Off
        ZTest LEqual
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            Name "Clouds"
            Cull Front
            Blend One OneMinusSrcAlpha // UC-T08-08: accum is already premultiplied by the composited sheet alpha.

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma target 3.5

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            #include "UC_Clouds.hlsl"
            float4 _UCSunDir;

            struct Attributes { float4 positionOS : POSITION; };
            struct Varyings { float4 positionCS : SV_POSITION; float3 viewDirWS : TEXCOORD0; };

            Varyings Vert(Attributes IN)
            {
                Varyings OUT;
                VertexPositionInputs v = GetVertexPositionInputs(IN.positionOS.xyz);
                OUT.positionCS = v.positionCS;
                OUT.viewDirWS = v.positionWS - _WorldSpaceCameraPos;
                return OUT;
            }

            float4 Frag(Varyings IN) : SV_Target
            {
                return UCSampleCloudDecks(normalize(IN.viewDirWS), _WorldSpaceCameraPos, _UCSunDir.xyz);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
