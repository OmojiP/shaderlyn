Shader "Rules/HL0358"
{
    SubShader
    {
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target
            {
                row_major float4 color = pos;
                return color;
            }
            ENDCG
        }
    }
}
