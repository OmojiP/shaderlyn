Shader "Rules/HL0380"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            cbuffer Skinning { float4x4 _Bones[1025]; };
            float4 vert(float4 pos : POSITION, uint bone : BLENDINDICES) : SV_POSITION { return mul(_Bones[bone], pos); }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return 1; }
            ENDHLSL
        }
    }
}
