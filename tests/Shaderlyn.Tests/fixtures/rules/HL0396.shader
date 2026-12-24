Shader "Rules/HL0396"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma use_dxc
            static const int TileSize = 16;
            _Static_assert(TileSize == 8, "TileSize");
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return 1; }
            ENDHLSL
        }
    }
}
