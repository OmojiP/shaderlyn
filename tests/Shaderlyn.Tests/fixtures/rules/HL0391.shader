Shader "Rules/HL0391"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { float3 color; color += pos.xyz; return float4(color, 1); }
            ENDHLSL
        }
    }
}
