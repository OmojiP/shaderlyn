Shader "Rules/HL0376"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            Texture2D<float4> _Map; int2 _Offset;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return _Map.Load(int3(pos.xy, 0), _Offset); }
            ENDHLSL
        }
    }
}
