Shader "Rules/HL0383"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            struct Light { float4 color; };
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { Light light = Light(pos); return light.color; }
            ENDHLSL
        }
    }
}
