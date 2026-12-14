Shader "Archon/MapModel"
{
    // Map models (MapModelRenderer): skinned figures standing on the heightmap, drawn instanced.
    // Per instance (_ModelInstances): a matrix from model space to anchor-relative world space, the anchor's
    // world x/z (its height comes from the heightmap), the row of the model's bone texture to skin with and a
    // fade (dithered). Per vertex: bone indices in uv1, weights in uv2 (MapModel).
    // _BoneTex: per row, per bone three texels = the first three rows of its skin matrix (point, linear).
    // Vertex colour (MapModel: COLOR_0, white without) multiplies the diffuse texture.
    // uv3: the vertex's ground point in model space (x, z; MapModel writes zeros for a model without _GROUND: the
    // anchor); the vertex stands on the terrain height there instead of the anchor's, so each part of a static model (a city's houses) sits on its own ground.
    Properties
    {
        _MainTex ("Diffuse", 2D) = "white" {}
        _ModelLightDir ("Light direction (towards the light)", Vector) = (-0.4, 0.8, -0.45, 0)
        _ModelLight ("Ambient, diffuse", Vector) = (0.5, 0.7, 0, 0)
        _ModelNightDesaturation ("Night desaturation", Float) = 0.6
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "Queue" = "Transparent-45"  // 2955 (MapModel.RenderQueue): after the draped lines (2890, 2900+), the atmosphere (2940) and the map labels (2950, ZTest Always), so names never cross a figure or a town; before markers (2960)
            "RenderPipeline" = "UniversalPipeline"
        }

        Pass
        {
            Name "MapModel"
            Tags { "LightMode" = "UniversalForward" }

            ZWrite On
            ZTest LEqual
            Cull Back

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Includes/DayNight.hlsl"

            struct ModelInstance
            {
                float4x4 local;
                float2 anchor;
                float row;
                float fade;
            };

            StructuredBuffer<ModelInstance> _ModelInstances;

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            TEXTURE2D(_BoneTex);
            TEXTURE2D(_HeightmapTexture);
            SAMPLER(sampler_HeightmapTexture);

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                float4 _ModelLightDir;
                float4 _ModelLight;
                float _ModelNightDesaturation;
            CBUFFER_END

            float _HeightScale;
            float4 _MapWorldBounds;

            struct Attributes
            {
                float3 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
                float4 bones : TEXCOORD1;
                float4 weights : TEXCOORD2;
                float2 ground : TEXCOORD3;
                float4 color : COLOR;
                uint instanceID : SV_InstanceID;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float3 positionWS : TEXCOORD2;
                float fade : TEXCOORD3;
                float3 color : TEXCOORD4;
            };

            float3x4 BoneMatrix(int bone, int row)
            {
                int x = bone * 3;
                return float3x4(
                    LOAD_TEXTURE2D(_BoneTex, int2(x, row)),
                    LOAD_TEXTURE2D(_BoneTex, int2(x + 1, row)),
                    LOAD_TEXTURE2D(_BoneTex, int2(x + 2, row)));
            }

            float TerrainHeight(float2 xz)
            {
                float2 terrainUV = (xz - _MapWorldBounds.xy) / max(_MapWorldBounds.zw, 1e-6);
                float h = SAMPLE_TEXTURE2D_LOD(_HeightmapTexture, sampler_HeightmapTexture, float2(terrainUV.x, 1.0 - terrainUV.y), 0).r;
                return (h - 0.5) * _HeightScale;
            }

            Varyings vert(Attributes input)
            {
                ModelInstance inst = _ModelInstances[input.instanceID];
                int row = (int)inst.row;

                float3x4 skin =
                    BoneMatrix((int)input.bones.x, row) * input.weights.x +
                    BoneMatrix((int)input.bones.y, row) * input.weights.y +
                    BoneMatrix((int)input.bones.z, row) * input.weights.z +
                    BoneMatrix((int)input.bones.w, row) * input.weights.w;
                float3 posMS = mul(skin, float4(input.positionOS, 1.0));
                float3 nrmMS = mul((float3x3)skin, input.normalOS);

                // the part's ground point (0, 0 without uv3: the anchor), turned and scaled with the figure
                float2 groundXZ = inst.anchor + mul((float3x3)inst.local, float3(input.ground.x, 0.0, input.ground.y)).xz;
                float3 anchor = float3(inst.anchor.x, TerrainHeight(groundXZ), inst.anchor.y);
                float3 posWS = anchor + mul(inst.local, float4(posMS, 1.0)).xyz;

                Varyings o;
                o.positionWS = posWS;
                o.positionCS = TransformWorldToHClip(posWS);
                o.normalWS = normalize(mul((float3x3)inst.local, nrmMS));
                o.uv = input.uv;
                o.fade = inst.fade;
                o.color = input.color.rgb;
                return o;
            }

            // 4x4 ordered dither, for the zoom fade
            float Dither(float2 pixel)
            {
                const float m[16] = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
                int2 p = int2(pixel) & 3;
                return (m[p.y * 4 + p.x] + 0.5) / 16.0;
            }

            half4 frag(Varyings input) : SV_Target
            {
                clip(input.fade - Dither(input.positionCS.xy));
                half3 albedo = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv).rgb * input.color;
                float3 n = normalize(input.normalWS);
                float ndl = saturate(dot(n, normalize(_ModelLightDir.xyz)));
                float3 color = albedo * (_ModelLight.x + _ModelLight.y * ndl);
                float2 mapUV = ArchonWorldToMapUV(input.positionWS, _MapWorldBounds);
                color = ArchonApplyNight(color, mapUV, _ModelNightDesaturation);
                return half4(color, 1.0);
            }
            ENDHLSL
        }
    }
}
