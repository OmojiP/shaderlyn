Shader "Rules/HL0612"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            uint _Channel;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { float4 color = 0; color[_Channel] = 1; return color; }
            ENDHLSL
        }
    }
}
