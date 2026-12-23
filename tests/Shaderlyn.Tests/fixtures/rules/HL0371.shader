Shader "Rules/HL0371"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { float a[2] = { pos.x, pos.y }; float2 v = a; return v.x; }
            ENDHLSL
        }
    }
}
