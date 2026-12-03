// Vertex animation texture (VAT) shader for baked soldier models.
// Positions and normals are sampled from two atlas clips and crossed-faded in the vertex shader,
// so 10k+ soldiers can be drawn with DOTS instancing and no skinned meshes or Animators.
Shader "Soldiers/SoldierVAT"
{
    Properties
    {
        _BaseMap ("Base Map", 2D) = "white" {}
        _BaseColor ("Base Color", Color) = (1, 1, 1, 1)
        _Smoothness ("Smoothness", Range(0, 1)) = 0.25
        _VatPositions ("VAT Positions", 2D) = "black" {}
        _VatNormals ("VAT Normals", 2D) = "black" {}
        _VatRowStep ("VAT Row Step", Float) = 0
        _VatRowsPerFrame ("VAT Rows Per Frame", Float) = 1
        [HideInInspector] _VatClipA ("VAT Clip A", Vector) = (0, 0, 0, 0)
        [HideInInspector] _VatClipB ("VAT Clip B", Vector) = (0, 0, 0, 0)
        [HideInInspector] _VatTime ("VAT Time", Vector) = (0, 0, 0, 0)
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry"
        }
        LOD 200

        HLSLINCLUDE
        #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            half4 _BaseColor;
            float _Smoothness;
            float4 _VatClipA;
            float4 _VatClipB;
            float4 _VatTime;
            float _VatRowStep;
            float _VatRowsPerFrame;
        CBUFFER_END

        TEXTURE2D(_BaseMap);
        SAMPLER(sampler_BaseMap);
        TEXTURE2D(_VatPositions);
        SAMPLER(sampler_VatPositions);
        TEXTURE2D(_VatNormals);
        SAMPLER(sampler_VatNormals);

        #ifdef UNITY_DOTS_INSTANCING_ENABLED
        UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
            UNITY_DOTS_INSTANCED_PROP(float4, _BaseColor)
            UNITY_DOTS_INSTANCED_PROP(float4, _VatClipA)
            UNITY_DOTS_INSTANCED_PROP(float4, _VatClipB)
            UNITY_DOTS_INSTANCED_PROP(float4, _VatTime)
        UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)

        static float4 unity_DOTS_Sampled_BaseColor;
        static float4 unity_DOTS_Sampled_VatClipA;
        static float4 unity_DOTS_Sampled_VatClipB;
        static float4 unity_DOTS_Sampled_VatTime;

        void SetupDOTSSoldierProperties()
        {
            unity_DOTS_Sampled_BaseColor = UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _BaseColor);
            unity_DOTS_Sampled_VatClipA = UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _VatClipA);
            unity_DOTS_Sampled_VatClipB = UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _VatClipB);
            unity_DOTS_Sampled_VatTime = UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _VatTime);
        }

        #define _BaseColor unity_DOTS_Sampled_BaseColor
        #define _VatClipA unity_DOTS_Sampled_VatClipA
        #define _VatClipB unity_DOTS_Sampled_VatClipB
        #define _VatTime unity_DOTS_Sampled_VatTime
        #else
        void SetupDOTSSoldierProperties()
        {
        }
        #endif

        struct SoldierAttributes
        {
            float4 positionOS : POSITION;
            float3 normalOS : NORMAL;
            float2 uv : TEXCOORD0;
            float2 vatUV : TEXCOORD3;
            UNITY_VERTEX_INPUT_INSTANCE_ID
        };

        // clip = (startRow, frameCount, fps, loop). Frames are blended so low bake rates stay smooth.
        float3 SampleVatPosition(float2 vatUV, float4 clip, float time)
        {
            float frames = max(clip.y, 1.0);
            float frame = time * clip.z;
            float f0;
            float f1;
            float t;

            if (clip.w > 0.5)
            {
                float wrapped = frac(frame / frames) * frames;
                f0 = floor(wrapped);
                f1 = fmod(f0 + 1.0, frames);
                t = wrapped - f0;
            }
            else
            {
                float clamped = clamp(frame, 0.0, frames - 1.0);
                f0 = floor(clamped);
                f1 = min(f0 + 1.0, frames - 1.0);
                t = clamped - f0;
            }

            float rowsPerFrame = max(_VatRowsPerFrame, 1.0);
            float rowA = ((clip.x + f0) * rowsPerFrame + vatUV.y + 0.5) * _VatRowStep;
            float rowB = ((clip.x + f1) * rowsPerFrame + vatUV.y + 0.5) * _VatRowStep;
            float3 a = SAMPLE_TEXTURE2D_LOD(_VatPositions, sampler_VatPositions, float2(vatUV.x, rowA), 0).xyz;
            float3 b = SAMPLE_TEXTURE2D_LOD(_VatPositions, sampler_VatPositions, float2(vatUV.x, rowB), 0).xyz;
            return lerp(a, b, t);
        }

        // Normals are stored as 2x 8-bit octahedral components packed into an RGHalf texture.
        float3 DecodeOctahedralNormal(float2 encoded)
        {
            float2 octahedral = encoded * 2.0 - 1.0;
            float3 normal = float3(octahedral.x, octahedral.y, 1.0 - abs(octahedral.x) - abs(octahedral.y));

            if (normal.z < 0.0)
            {
                normal.xy = (1.0 - abs(normal.yx)) * float2(
                    normal.x >= 0.0 ? 1.0 : -1.0,
                    normal.y >= 0.0 ? 1.0 : -1.0);
            }

            return normalize(normal);
        }

        float3 SampleVatNormal(float2 vatUV, float4 clip, float time)
        {
            float frames = max(clip.y, 1.0);
            float frame = time * clip.z;
            float f0;
            float f1;
            float t;

            if (clip.w > 0.5)
            {
                float wrapped = frac(frame / frames) * frames;
                f0 = floor(wrapped);
                f1 = fmod(f0 + 1.0, frames);
                t = wrapped - f0;
            }
            else
            {
                float clamped = clamp(frame, 0.0, frames - 1.0);
                f0 = floor(clamped);
                f1 = min(f0 + 1.0, frames - 1.0);
                t = clamped - f0;
            }

            float rowsPerFrame = max(_VatRowsPerFrame, 1.0);
            float rowA = ((clip.x + f0) * rowsPerFrame + vatUV.y + 0.5) * _VatRowStep;
            float rowB = ((clip.x + f1) * rowsPerFrame + vatUV.y + 0.5) * _VatRowStep;
            float2 normalA = SAMPLE_TEXTURE2D_LOD(_VatNormals, sampler_VatNormals, float2(vatUV.x, rowA), 0).xy;
            float2 normalB = SAMPLE_TEXTURE2D_LOD(_VatNormals, sampler_VatNormals, float2(vatUV.x, rowB), 0).xy;
            return DecodeOctahedralNormal(lerp(normalA, normalB, t));
        }

        // Falls back to the mesh's static position/normal when no VAT is bound (material preview).
        // Skips the second clip entirely unless a crossfade is in progress, which halves the
        // vertex texture fetches in the common steady state.
        void SampleSoldierVat(float2 vatUV, float3 inputPositionOS, float3 inputNormalOS,
            out float3 positionOS, out float3 normalOS)
        {
            positionOS = inputPositionOS;
            normalOS = inputNormalOS;

            if (_VatRowStep <= 0.0)
                return;

            float blend = saturate(_VatTime.z);

            if (blend <= 0.001)
            {
                positionOS = SampleVatPosition(vatUV, _VatClipA, _VatTime.x);
                normalOS = SampleVatNormal(vatUV, _VatClipA, _VatTime.x);
                return;
            }

            if (blend >= 0.999)
            {
                positionOS = SampleVatPosition(vatUV, _VatClipB, _VatTime.y);
                normalOS = SampleVatNormal(vatUV, _VatClipB, _VatTime.y);
                return;
            }

            float3 positionA = SampleVatPosition(vatUV, _VatClipA, _VatTime.x);
            float3 positionB = SampleVatPosition(vatUV, _VatClipB, _VatTime.y);
            positionOS = lerp(positionA, positionB, blend);

            float3 normalA = SampleVatNormal(vatUV, _VatClipA, _VatTime.x);
            float3 normalB = SampleVatNormal(vatUV, _VatClipB, _VatTime.y);
            normalOS = normalize(lerp(normalA, normalB, blend));
        }

        // Shadow and depth passes only need the deformed position.
        void SampleSoldierVatPosition(float2 vatUV, float3 inputPositionOS, out float3 positionOS)
        {
            positionOS = inputPositionOS;

            if (_VatRowStep <= 0.0)
                return;

            float blend = saturate(_VatTime.z);

            if (blend <= 0.001)
            {
                positionOS = SampleVatPosition(vatUV, _VatClipA, _VatTime.x);
                return;
            }

            if (blend >= 0.999)
            {
                positionOS = SampleVatPosition(vatUV, _VatClipB, _VatTime.y);
                return;
            }

            float3 positionA = SampleVatPosition(vatUV, _VatClipA, _VatTime.x);
            float3 positionB = SampleVatPosition(vatUV, _VatClipB, _VatTime.y);
            positionOS = lerp(positionA, positionB, blend);
        }
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            ZWrite On
            Cull Back

            HLSLPROGRAM
            #pragma vertex SoldierForwardVertex
            #pragma fragment SoldierForwardFragment

            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fog
            #pragma multi_compile_instancing

            struct SoldierVaryings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float2 uv : TEXCOORD2;
                float fogFactor : TEXCOORD3;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            SoldierVaryings SoldierForwardVertex(SoldierAttributes input)
            {
                SoldierVaryings output = (SoldierVaryings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                SetupDOTSSoldierProperties();

                float3 positionOS;
                float3 normalOS;
                SampleSoldierVat(input.vatUV, input.positionOS.xyz, input.normalOS, positionOS, normalOS);

                VertexPositionInputs positionInputs = GetVertexPositionInputs(positionOS);
                output.positionCS = positionInputs.positionCS;
                output.positionWS = positionInputs.positionWS;
                output.normalWS = TransformObjectToWorldNormal(normalOS);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                output.fogFactor = ComputeFogFactor(positionInputs.positionCS.z);
                return output;
            }

            half4 SoldierForwardFragment(SoldierVaryings input) : SV_Target
            {
                half4 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;

                InputData inputData = (InputData)0;
                inputData.positionWS = input.positionWS;
                inputData.positionCS = input.positionCS;
                inputData.normalWS = NormalizeNormalPerPixel(input.normalWS);
                inputData.viewDirectionWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                inputData.shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                inputData.fogCoord = input.fogFactor;
                inputData.vertexLighting = half3(0.0, 0.0, 0.0);
                inputData.bakedGI = SampleSH(inputData.normalWS);
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(input.positionCS);
                inputData.shadowMask = half4(1.0, 1.0, 1.0, 1.0);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo.rgb;
                surfaceData.alpha = 1.0;
                surfaceData.metallic = 0.0;
                surfaceData.smoothness = _Smoothness;
                surfaceData.occlusion = 1.0;
                surfaceData.normalTS = half3(0.0, 0.0, 1.0);

                half4 color = UniversalFragmentPBR(inputData, surfaceData);
                color.rgb = MixFog(color.rgb, inputData.fogCoord);
                return color;
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Back

            HLSLPROGRAM
            #pragma vertex SoldierShadowVertex
            #pragma fragment SoldierShadowFragment
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            float3 _LightDirection;
            float3 _LightPosition;

            struct SoldierShadowVaryings
            {
                float4 positionCS : SV_POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            SoldierShadowVaryings SoldierShadowVertex(SoldierAttributes input)
            {
                SoldierShadowVaryings output = (SoldierShadowVaryings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                SetupDOTSSoldierProperties();

                float3 positionOS;
                SampleSoldierVatPosition(input.vatUV, input.positionOS.xyz, out positionOS);

                float3 positionWS = TransformObjectToWorld(positionOS);
                float3 normalWS = TransformObjectToWorldNormal(input.normalOS);

                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                float3 lightDirectionWS = normalize(_LightPosition - positionWS);
                #else
                float3 lightDirectionWS = _LightDirection;
                #endif

                float4 positionCS = TransformWorldToHClip(ApplyShadowBias(positionWS, normalWS, lightDirectionWS));

                #if UNITY_REVERSED_Z
                positionCS.z = min(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                positionCS.z = max(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif

                output.positionCS = positionCS;
                return output;
            }

            half4 SoldierShadowFragment(SoldierShadowVaryings input) : SV_Target
            {
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }

            ZWrite On
            ColorMask 0
            Cull Back

            HLSLPROGRAM
            #pragma vertex SoldierDepthVertex
            #pragma fragment SoldierDepthFragment

            struct SoldierDepthVaryings
            {
                float4 positionCS : SV_POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            SoldierDepthVaryings SoldierDepthVertex(SoldierAttributes input)
            {
                SoldierDepthVaryings output = (SoldierDepthVaryings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                SetupDOTSSoldierProperties();

                float3 positionOS;
                SampleSoldierVatPosition(input.vatUV, input.positionOS.xyz, out positionOS);

                output.positionCS = TransformObjectToHClip(positionOS);
                return output;
            }

            half4 SoldierDepthFragment(SoldierDepthVaryings input) : SV_Target
            {
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }

            ZWrite On
            Cull Back

            HLSLPROGRAM
            #pragma vertex SoldierDepthNormalsVertex
            #pragma fragment SoldierDepthNormalsFragment

            struct SoldierDepthNormalsVaryings
            {
                float4 positionCS : SV_POSITION;
                float3 normalWS : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            SoldierDepthNormalsVaryings SoldierDepthNormalsVertex(SoldierAttributes input)
            {
                SoldierDepthNormalsVaryings output = (SoldierDepthNormalsVaryings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                SetupDOTSSoldierProperties();

                float3 positionOS;
                float3 normalOS;
                SampleSoldierVat(input.vatUV, input.positionOS.xyz, input.normalOS, positionOS, normalOS);

                output.positionCS = TransformObjectToHClip(positionOS);
                output.normalWS = TransformObjectToWorldNormal(normalOS);
                return output;
            }

            half4 SoldierDepthNormalsFragment(SoldierDepthNormalsVaryings input) : SV_Target
            {
                float3 normalWS = NormalizeNormalPerPixel(input.normalWS);
                return half4(NormalizeNormalPerPixel(TransformWorldToViewDir(normalWS, true)), 0.0);
            }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
