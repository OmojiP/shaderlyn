Shader "Rules/HL0424"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma use_dxc

            struct Light
            {
                float4 color;

                Light Copy() { return this; }
            };

            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag(float4 p : SV_POSITION) : SV_Target
            {
                Light light;
                light.color = p;
                return light.Copy().color;
            }
            ENDHLSL
        }
    }
}
