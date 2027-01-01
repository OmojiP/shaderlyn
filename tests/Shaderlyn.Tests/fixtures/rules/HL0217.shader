Shader "Rules/HL0217"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            cbuffer Params : register(b1) { float4 _Color; }
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            [RootSignature("CBV(b1) SRV(t0)")]
            float4 frag(float4 pos : SV_POSITION) : SV_Target { return _Color; }
            ENDHLSL
        }
    }
}
