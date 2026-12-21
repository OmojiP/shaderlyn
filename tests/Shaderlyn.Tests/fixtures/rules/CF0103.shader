Shader "Rules/CF0103"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #pragma multi_compile _ _LIMIT1
            #pragma multi_compile _ _LIMIT2
            #pragma multi_compile _ _LIMIT3
            #pragma multi_compile _ _LIMIT4
            #pragma multi_compile _ _LIMIT5
            #pragma multi_compile _ _LIMIT6
            #pragma multi_compile _ _LIMIT7
            #pragma multi_compile _ _LIMIT8
            #pragma multi_compile _ _LIMIT9
            #pragma multi_compile _ _BLOCK

            // 1 つの文で 10 個のキーワードのマクロを使用するので、組み合わせ (1024 通り) が複製の上限 (256 通り) を超える。
            // 残りの構成は別の木で解析するが、if の本体が構成によって文にもブロックにもなるので、木どうしの対応が取れない。
            #ifdef _LIMIT1
            #define LIMIT1 if (v < 1)
            #else
            #define LIMIT1
            #endif
            #ifdef _LIMIT2
            #define LIMIT2 if (v < 2)
            #else
            #define LIMIT2
            #endif
            #ifdef _LIMIT3
            #define LIMIT3 if (v < 3)
            #else
            #define LIMIT3
            #endif
            #ifdef _LIMIT4
            #define LIMIT4 if (v < 4)
            #else
            #define LIMIT4
            #endif
            #ifdef _LIMIT5
            #define LIMIT5 if (v < 5)
            #else
            #define LIMIT5
            #endif
            #ifdef _LIMIT6
            #define LIMIT6 if (v < 6)
            #else
            #define LIMIT6
            #endif
            #ifdef _LIMIT7
            #define LIMIT7 if (v < 7)
            #else
            #define LIMIT7
            #endif
            #ifdef _LIMIT8
            #define LIMIT8 if (v < 8)
            #else
            #define LIMIT8
            #endif
            #ifdef _LIMIT9
            #define LIMIT9 if (v < 9)
            #else
            #define LIMIT9
            #endif
            #ifdef _BLOCK
            #define BODY { v = 1; }
            #else
            #define BODY v = 2;
            #endif

            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }

            half4 frag() : SV_Target
            {
                half v = 0;
                if (v > 0)
                    LIMIT1 LIMIT2 LIMIT3 LIMIT4 LIMIT5 LIMIT6 LIMIT7 LIMIT8 LIMIT9 BODY
                return v;
            }
            ENDHLSL
        }
    }
}
