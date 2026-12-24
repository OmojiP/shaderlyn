Shader "Rules/HL0377"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma use_dxc
            [NodeDispatchGrid(0, 1, 1)] void Node() { }
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return pos; }
            ENDHLSL
        }
    }
}
