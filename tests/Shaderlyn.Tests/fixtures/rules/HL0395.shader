Shader "Rules/HL0395"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            struct Input { float4 pos : SV_POSITION; centroid int material : TEXCOORD0; };
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(Input i) : SV_Target { return i.material; }
            ENDHLSL
        }
    }
}
