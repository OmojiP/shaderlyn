Shader "Rules/HL0379"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma use_dxc
            #pragma vertex vert
            #pragma fragment frag
            struct Weights { vector<float, 8> values; };
            ConstantBuffer<Weights> _Weights;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return 1; }
            ENDHLSL
        }
    }
}
