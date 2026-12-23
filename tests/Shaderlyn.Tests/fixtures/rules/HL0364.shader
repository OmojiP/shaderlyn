Shader "Rules/HL0364"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float2 uv; float2x2 m;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return (uv + m).xyxy; }
            ENDHLSL
        }
    }
}
