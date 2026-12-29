Shader "Rules/HL0611"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            RWTexture2D<float4> _Result : register(u1);
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { _Result[uint2(pos.xy)].a = 1; return 0; }
            ENDHLSL
        }
    }
}
