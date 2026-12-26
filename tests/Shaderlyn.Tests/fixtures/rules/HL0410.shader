Shader "Rules/HL0410"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 _Tint;
            float Brightness() { return 0.5; }
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target
            {
                return _Tint * Brightness;
            }
            ENDHLSL
        }
    }
}
