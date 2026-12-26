Shader "Rules/HL0409"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            uint _Mode;
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target
            {
                float4 color = 0;
                switch (_Mode)
                {
                    case 0: color = 1; break;
                    case 0: color = 2; break;
                }
                return color;
            }
            ENDHLSL
        }
    }
}
