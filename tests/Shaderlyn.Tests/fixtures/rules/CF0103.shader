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
            #pragma multi_compile _ _MODE_A _MODE_B _MODE_C _MODE_D _MODE_E _MODE_F _MODE_G _MODE_H _MODE_I _MODE_J _MODE_K _MODE_L _MODE_M _MODE_N _MODE_O _MODE_P

            // 定義が 17 通りある。複製の上限 (16 通り) を超えるので、巻き上げの対象外である。
            // さらに、if の本体そのものが構成によって文にもブロックにもなる。
            // if 文自身のトークンは変わらないため、選択肢として分ける単位も見つからない。
            #ifdef _MODE_A
            #define BODY { v = 1; }
            #elif defined(_MODE_B)
            #define BODY v = 2;
            #elif defined(_MODE_C)
            #define BODY v = 3;
            #elif defined(_MODE_D)
            #define BODY v = 4;
            #elif defined(_MODE_E)
            #define BODY v = 5;
            #elif defined(_MODE_F)
            #define BODY v = 6;
            #elif defined(_MODE_G)
            #define BODY v = 7;
            #elif defined(_MODE_H)
            #define BODY v = 8;
            #elif defined(_MODE_I)
            #define BODY v = 9;
            #elif defined(_MODE_J)
            #define BODY v = 10;
            #elif defined(_MODE_K)
            #define BODY v = 11;
            #elif defined(_MODE_L)
            #define BODY v = 12;
            #elif defined(_MODE_M)
            #define BODY v = 13;
            #elif defined(_MODE_N)
            #define BODY v = 14;
            #elif defined(_MODE_O)
            #define BODY v = 15;
            #elif defined(_MODE_P)
            #define BODY v = 16;
            #else
            #define BODY v = 17;
            #endif

            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }

            half4 frag() : SV_Target
            {
                half v = 0;
                if (v > 0)
                    BODY
                return v;
            }
            ENDHLSL
        }
    }
}
