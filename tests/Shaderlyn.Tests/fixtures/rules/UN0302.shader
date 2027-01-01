Shader "Rules/UN0302"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            Texture2D _MainTex;
            SamplerState my_sampler;

            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag(float4 p : SV_POSITION) : SV_Target { return _MainTex.Sample(my_sampler, p.xy); }
            ENDHLSL
        }
    }
}
