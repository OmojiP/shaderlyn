Shader "Rules/HL0369"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma geometry geom
            struct V { float4 pos : SV_POSITION; };
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            [maxvertexcount(3)]
            void geom(triangle V input[2], inout TriangleStream<V> stream) { stream.Append(input[0]); }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return 0; }
            ENDHLSL
        }
    }
}
