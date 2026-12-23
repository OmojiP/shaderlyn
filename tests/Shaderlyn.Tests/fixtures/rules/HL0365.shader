Shader "Rules/HL0365"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            StructuredBuffer<float4> _Points;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { _Points[0].x = 1; return _Points[0]; }
            ENDHLSL
        }
    }
}
