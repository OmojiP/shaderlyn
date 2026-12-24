Shader "Rules/HL0398"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            string GetName() { return "main"; }
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return 1; }
            ENDHLSL
        }
    }
}
