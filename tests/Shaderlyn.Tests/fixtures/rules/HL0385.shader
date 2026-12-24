Shader "Rules/HL0385"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { [branch][flatten] if (pos.x > 0) { return 1; } return 0; }
            ENDHLSL
        }
    }
}
