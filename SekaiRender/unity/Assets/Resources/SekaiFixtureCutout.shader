Shader "Sekai/Desktop/FixtureCutout"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Color ("Color", Color) = (1, 1, 1, 1)
        _Cutoff ("Alpha Cutoff", Range(0.0, 1.0)) = 0.5
        _Cull ("Cull Mode", Float) = 0
    }
    SubShader
    {
        Tags
        {
            "RenderType" = "TransparentCutout"
            "Queue" = "AlphaTest"
            "IgnoreProjector" = "True"
        }

        // SceneSekaiRenderer's OpaqueForward pass draws ShaderTagId("SRPDefaultUnlit")
        Pass
        {
            Name "SRPDefaultUnlit"
            Tags { "LightMode" = "SRPDefaultUnlit" }
            Cull [_Cull]
            ZWrite On
            ZTest LEqual

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            fixed _Cutoff;

            float4 _MainLightPosition;
            half4 _MainLightColor;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 worldNormal : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 col = tex2D(_MainTex, i.uv) * _Color;
                clip(col.a - _Cutoff);

                float3 n = normalize(i.worldNormal);
                float3 lDir = length(_MainLightPosition.xyz) > 0.001
                    ? normalize(_MainLightPosition.xyz)
                    : normalize(float3(0.35, 0.78, 0.52));
                float halfLambert = saturate(dot(n, lDir) * 0.5 + 0.5);

                float3 mainLight = _MainLightColor.rgb;
                if (dot(mainLight, mainLight) < 0.0001)
                    mainLight = float3(0.95, 0.94, 0.92);

                float3 ambient = unity_AmbientSky.rgb;
                if (dot(ambient, ambient) < 0.0001)
                    ambient = float3(0.76, 0.77, 0.80);

                // Soft studio shading matching URP Simple Lit + MySEKAI flat ambient
                float3 lighting = ambient * 0.62 + mainLight * (0.28 + 0.52 * halfLambert);
                col.rgb *= min(lighting, float3(1.12, 1.12, 1.12));
                col.a = 1.0;
                return col;
            }
            ENDCG
        }
    }
    FallBack "Unlit/Transparent Cutout"
}
