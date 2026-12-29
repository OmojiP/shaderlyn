Shader "Rules/HL0214"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION, float2 uv) : SV_Target { return uv.x; }
            ENDHLSL
        }
    }
}
