Shader "Rules/HL0394"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            Texture2D _T;
            SamplerState sampler_T;

            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag(float4 p : SV_POSITION) : SV_Target { return _T.GatherGreen(sampler_T, p.xy); }
            ENDHLSL
        }
    }
}
