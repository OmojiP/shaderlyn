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
            float4 frag(float4 p : SV_POSITION) : SV_Target { return isnormal(p.x) ? 1 : 0; }
            ENDHLSL
        }
    }
}
