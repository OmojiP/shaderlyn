Shader "Rules/UN0305"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma use_dxc

            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag(float4 p : SV_POSITION) : SV_Target { return vk::RawBufferLoad(uint64_t(0)); }
            ENDHLSL
        }
    }
}
