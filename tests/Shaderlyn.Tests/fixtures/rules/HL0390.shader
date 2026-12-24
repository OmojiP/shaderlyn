Shader "Rules/HL0390"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            void GetColor(out float4 color) { color.rgb = 1; }
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { float4 color; GetColor(color); return color; }
            ENDHLSL
        }
    }
}
