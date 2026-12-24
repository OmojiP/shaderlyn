Shader "Rules/HL0378"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float Remap(half x) { return x; } float Remap(float x) { return x * 2; }
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return Remap(0.5); }
            ENDHLSL
        }
    }
}
