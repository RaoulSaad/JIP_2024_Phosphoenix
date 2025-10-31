Shader "Unlit/AlphaToGrayscaleOverRGBA"
{
    Properties
    {
        _MainTex ("Grayscale Alpha8 (Foreground)", 2D) = "white" {}
        _BackgroundTex ("Background RGBA", 2D) = "black" {}
        _ScaleFactor ("Scale Factor", Float) = 1.0
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" }
        LOD 100

        Pass
        {
            ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha
            Cull Off
            Fog { Mode Off }

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #pragma multi_compile_instancing
            #pragma multi_compile _ UNITY_SINGLE_PASS_STEREO

            #include "UnityCG.cginc"

            sampler2D _MainTex;
            sampler2D _BackgroundTex;
            float _ScaleFactor;

            struct appdata_t {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f {
                float2 uv : TEXCOORD0;
                float4 vertex : SV_POSITION;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert (appdata_t v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target {
                float2 bgUV = i.uv;
                
                // Sizes of foreground and background textures (hardcoded or passed via shader properties)
                float2 fgSize = float2(401.0, 484.0);
                float2 bgSize = float2(4400.0, 2475.0); // float2(2048, 1024.0);

                float2 fgAspect = fgSize / fgSize.y;
                float2 bgAspect = bgSize / fgSize.y;

                float2 scale = (bgSize / fgSize) * _ScaleFactor;
                float2 fgUV = (bgUV - 0.5) * scale + 0.5;

                float4 bgColor = tex2D(_BackgroundTex, bgUV);
                
                // ----- Only background -----
                float3 finalColor = bgColor;
                float outAlpha = bgColor.a;
                
                // ----- Foreground sampling (Alpha8) -----
                if (all(fgUV >= 0.0) && all(fgUV <= 1.0))
                {
                    float fgAlpha = tex2D(_MainTex, fgUV).a;
                    float3 fgColor = float3(fgAlpha, fgAlpha, fgAlpha);

                    // ----- Composite -----
                    finalColor = lerp(bgColor.rgb, fgColor, fgAlpha);
                    outAlpha = max(fgAlpha, bgColor.a);
                }

                return float4(finalColor, outAlpha);
            }
            ENDCG
        }
    }
}
