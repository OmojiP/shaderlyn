Shader "Rules/HL0373"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            Texture2D<float4> _First;
            Texture2D<float4> _Second;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return (pos.x > 2 ? _First : _Second).Load(int3(0, 0, 0)); }
            ENDHLSL
        }
    }
}
