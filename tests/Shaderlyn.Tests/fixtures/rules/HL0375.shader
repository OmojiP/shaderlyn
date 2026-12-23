Shader "Rules/HL0375"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            Texture2D<float4> _Map;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { uint2 pixel = (uint2)pos.xy; return _Map.Load(pixel); }
            ENDHLSL
        }
    }
}
