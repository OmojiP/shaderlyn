Shader "Rules/HL0388"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            uint _Count;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { float r = 0; [unroll] for (uint i = 0; i < _Count; i++) { r += 0.5; } return r; }
            ENDHLSL
        }
    }
}
