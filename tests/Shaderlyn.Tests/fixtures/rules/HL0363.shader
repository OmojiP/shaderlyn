Shader "Rules/HL0363"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float2 uv;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return (float4)uv; }
            ENDHLSL
        }
    }
}
