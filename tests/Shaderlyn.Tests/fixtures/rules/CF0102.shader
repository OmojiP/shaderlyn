Shader "Rules/CF0102"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma shader_feature_local _K1
            #pragma shader_feature_local _K2
            #pragma shader_feature_local _K3
            #pragma shader_feature_local _K4
            #pragma shader_feature_local _K5
            #pragma shader_feature_local _K6
            #pragma shader_feature_local _K7
            #pragma shader_feature_local _K8
            #pragma shader_feature_local _K9
            #pragma shader_feature_local _K10
            #pragma shader_feature_local _K11
            #pragma shader_feature_local _K12
            #pragma shader_feature_local _K13
            #pragma shader_feature_local _K14
            #pragma shader_feature_local _K15
            #pragma shader_feature_local _K16
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #ifdef _K1
            #define V1 1.0
            #else
            #define V1 0.0
            #endif
            #ifdef _K2
            #define V2 1.0
            #else
            #define V2 0.0
            #endif
            #ifdef _K3
            #define V3 1.0
            #else
            #define V3 0.0
            #endif
            #ifdef _K4
            #define V4 1.0
            #else
            #define V4 0.0
            #endif
            #ifdef _K5
            #define V5 1.0
            #else
            #define V5 0.0
            #endif
            #ifdef _K6
            #define V6 1.0
            #else
            #define V6 0.0
            #endif
            #ifdef _K7
            #define V7 1.0
            #else
            #define V7 0.0
            #endif
            #ifdef _K8
            #define V8 1.0
            #else
            #define V8 0.0
            #endif
            #ifdef _K9
            #define V9 1.0
            #else
            #define V9 0.0
            #endif
            #ifdef _K10
            #define V10 1.0
            #else
            #define V10 0.0
            #endif
            #ifdef _K11
            #define V11 1.0
            #else
            #define V11 0.0
            #endif
            #ifdef _K12
            #define V12 1.0
            #else
            #define V12 0.0
            #endif
            #ifdef _K13
            #define V13 1.0
            #else
            #define V13 0.0
            #endif
            #ifdef _K14
            #define V14 1.0
            #else
            #define V14 0.0
            #endif
            #ifdef _K15
            #define V15 1.0
            #else
            #define V15 0.0
            #endif
            #ifdef _K16
            #define V16 1.0
            #else
            #define V16 0.0
            #endif
            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            half4 frag() : SV_Target { return V1 + V2 + V3 + V4 + V5 + V6 + V7 + V8 + V9 + V10 + V11 + V12 + V13 + V14 + V15 + V16; }
            ENDHLSL
        }
    }
}
