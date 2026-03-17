Shader "Custom/StereoBlend"
{
    Properties
    {
        _LeftTex  ("Left Eye",  2D) = "black" {}
        _RightTex ("Right Eye", 2D) = "black" {}
        _BlendStart ("Blend Start (0-1)", Range(0, 1)) = 0.35
        _BlendEnd   ("Blend End (0-1)",   Range(0, 1)) = 0.65
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        LOD 100
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _LeftTex;
            sampler2D _RightTex;
            float _BlendStart;
            float _BlendEnd;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float2 uv : TEXCOORD0;
                float4 vertex : SV_POSITION;
            };

            v2f vert (appdata v)
            {
                v2f o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                fixed4 left  = tex2D(_LeftTex,  i.uv);
                fixed4 right = tex2D(_RightTex, i.uv);

                // Smooth cross-fade: left dominates before _BlendStart,
                // right dominates after _BlendEnd, linear blend in between.
                float t = saturate((i.uv.x - _BlendStart) / (_BlendEnd - _BlendStart));

                return lerp(left, right, t);
            }
            ENDCG
        }
    }
}
