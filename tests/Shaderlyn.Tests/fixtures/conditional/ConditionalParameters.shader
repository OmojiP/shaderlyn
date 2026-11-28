Shader "Conditional/ConditionalParameters"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #pragma multi_compile _ _A
            #pragma multi_compile _ _B

            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }

            // 仮引数を条件で足す。区切りの , は分岐の先頭にある。
            void Encode(float4 color
                , out float4 out0
            #if defined(_A) || defined(_B)
                , out float4 out1
            #endif
            #if defined(_B)
                , out float4 out2
            #endif
            )
            {
                out0 = color;
            #if defined(_A) || defined(_B)
                out1 = color * 2;
            #endif
            #if defined(_B)
                out2 = color * 3;
            #endif
            }

            // 同じ名前の仮引数を、条件ごとに違う型で書き分ける。区切りの , は分岐の末尾にある。
            float Scale(
            #ifdef _A
                float2 factor,
            #else
                float factor,
            #endif
                float value)
            {
                return value * factor.x;
            }

            half4 frag() : SV_Target
            {
                float4 a;
            #if defined(_A) || defined(_B)
                float4 b;
            #endif
            #if defined(_B)
                float4 c;
            #endif
                Encode(1
                    , a
            #if defined(_A) || defined(_B)
                    , b
            #endif
            #if defined(_B)
                    , c
            #endif
                    );

                // _A だけが有効な構成でだけ通る呼び出し。仮引数は 3 個である。
            #if defined(_A) && !defined(_B)
                float4 d;
                Encode(2, a, d);
            #endif

                float s = Scale(
            #ifdef _A
                    float2(1, 2),
            #else
                    1,
            #endif
                    3);

                // 誤り: 宣言されていない名前。どの構成でも報告する。
                return a.x + s + undeclaredName;
            }
            ENDHLSL
        }
    }
}
