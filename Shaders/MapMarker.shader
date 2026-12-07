Shader "Archon/MapMarker"
{
    // Map markers (MapMarkerRenderer): atlas sprites standing on the heightmap at a map position, facing the
    // camera at a screen size. Per vertex: position = anchor on the map plane, uv = atlas uv,
    // uv1 = (corner x, y in sprite px from the pivot, screen px per sprite px, world units per map px),
    // uv2 = zoom fade (screen px per map px: hidden below x, shown above y).
    Properties
    {
        _MainTex ("Atlas", 2D) = "black" {}
        _MarkerGrowth ("Growth (reference zoom, exponent, min, max)", Vector) = (1, 0.25, 0.85, 1.6)
        _HeightmapTexture ("Heightmap", 2D) = "gray" {}
        _HeightScale ("Height Scale", Float) = 10.0
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "Transparent-40"
            "RenderPipeline" = "UniversalPipeline"
        }

        Pass
        {
            Name "MapMarker"

            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest Always
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            TEXTURE2D(_HeightmapTexture);
            SAMPLER(sampler_HeightmapTexture);

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                float4 _HeightmapTexture_ST;
                float4 _MarkerGrowth;
                float _HeightScale;
                float4 _MapWorldBounds;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                float4 corner : TEXCOORD1;
                float2 fade : TEXCOORD2;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float fade : TEXCOORD1;
            };

            float TerrainHeight(float3 posWS)
            {
                float2 terrainUV = (posWS.xz - _MapWorldBounds.xy) / _MapWorldBounds.zw;
                float2 heightUV = TRANSFORM_TEX(float2(terrainUV.x, 1.0 - terrainUV.y), _HeightmapTexture);
                float h = SAMPLE_TEXTURE2D_LOD(_HeightmapTexture, sampler_HeightmapTexture, heightUV, 0).r;
                return (h - 0.5) * _HeightScale;
            }

            Varyings vert(Attributes input)
            {
                Varyings output;
                float3 anchor = float3(input.positionOS.x, 0, input.positionOS.z);
                anchor.y = TerrainHeight(anchor);

                // Screen px per world unit at the anchor, and the zoom as screen px per map px
                float4 anchorCS = TransformWorldToHClip(anchor);
                float worldPerScreenPx = 2.0 * max(anchorCS.w, 1e-3) / (abs(UNITY_MATRIX_P[1][1]) * _ScreenParams.y);
                float zoom = input.corner.w / worldPerScreenPx;

                float grow = clamp(pow(max(zoom / max(_MarkerGrowth.x, 1e-4), 1e-4), _MarkerGrowth.y),
                                   _MarkerGrowth.z, _MarkerGrowth.w);
                float2 offset = input.corner.xy * input.corner.z * grow * worldPerScreenPx;

                // Billboard: offset in view space (x right, y up), so the sprite faces the camera upright
                float3 anchorVS = TransformWorldToView(anchor);
                output.positionCS = TransformWViewToHClip(anchorVS + float3(offset, 0));
                output.uv = input.uv;
                output.fade = input.fade.y > input.fade.x ? smoothstep(input.fade.x, input.fade.y, zoom) : 1.0;
                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                half4 c = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv);
                c.a *= input.fade;
                clip(c.a - 0.003);
                return c;
            }
            ENDHLSL
        }
    }
}
