Shader "Rules/HL0392"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float3 GetColor(float2 uv);
            float4 GetColor(float2 uv) { return float4(uv, 0, 1); }
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return 1; }
            ENDHLSL
        }
    }
}
