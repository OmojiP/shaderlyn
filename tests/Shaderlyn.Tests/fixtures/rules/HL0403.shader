Shader "Rules/HL0403"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            [earlydepthstencil()]
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return pos; }
            ENDHLSL
        }
    }
}
