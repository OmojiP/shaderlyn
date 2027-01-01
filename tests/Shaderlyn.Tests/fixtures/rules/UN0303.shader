Shader "Rules/UN0303"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            float4 vert(float4 p : POSITION, float4 q : TEXCOORD8) : SV_POSITION { return p + q; }
            float4 frag() : SV_Target { return 1; }
            ENDHLSL
        }
    }
}
