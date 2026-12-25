Shader "Rules/HL0407"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            RWStructuredBuffer<uint> _FreeList : register(u1);
            float4 vert(float4 pos : POSITION) : SV_POSITION { return pos; }
            float4 frag(float4 pos : SV_POSITION) : SV_Target
            {
                uint added = _FreeList.IncrementCounter();
                uint removed = _FreeList.DecrementCounter();
                return added + removed;
            }
            ENDHLSL
        }
    }
}
