Shader "Rules/UN0304"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            Texture1D _Ramp;

            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag() : SV_Target { return _Ramp.Load(int2(0, 0)); }
            ENDHLSL
        }
    }
}
