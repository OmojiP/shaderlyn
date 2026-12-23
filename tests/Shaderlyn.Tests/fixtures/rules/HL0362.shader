Shader "Rules/HL0362"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma use_dxc
            struct [raypayload] RayPayload { float depth : read(miss); };
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return pos; }
            ENDHLSL
        }
    }
}
