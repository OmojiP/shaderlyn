Shader "Rules/HL0366"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float Sum(int n) { return n > 0 ? Sum(n - 1) + 1 : 0; }
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return Sum(3); }
            ENDHLSL
        }
    }
}
