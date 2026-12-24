Shader "Rules/HL0393"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            Texture2D _Layers[4]; uint _Index;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return _Layers[_Index].Load(int3(pos.xy, 0)); }
            ENDHLSL
        }
    }
}
