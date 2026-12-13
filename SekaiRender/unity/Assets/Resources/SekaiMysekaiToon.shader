Shader "Sekai/Desktop/MysekaiToon"
{
    Properties
    {
        _BaseMap ("Texture", 2D) = "white" {}
        _MainTex ("MainTex", 2D) = "white" {}
        _BaseColor ("Base Color", Color) = (1, 1, 1, 1)
        _Color ("Color", Color) = (1, 1, 1, 1)
        _ShadowTint ("Shadow Tint", Color) = (0.86, 0.84, 0.91, 1)
        _RimColor ("Rim Color", Color) = (1, 0.98, 0.96, 0.14)
        _ShadeShift ("Shade Shift", Range(-0.5, 0.5)) = -0.05
        _ShadeFeather ("Shade Feather", Range(0.02, 0.5)) = 0.16
        _Cull ("Cull Mode", Float) = 2
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" "RenderPipeline"="UniversalPipeline" }
        Cull [_Cull]
        ZWrite On
        ZTest LEqual

        Pass
        {
            Name "MysekaiDesktopToon"
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _BaseMap;
            float4 _BaseMap_ST;
            fixed4 _BaseColor;
            fixed4 _Color;
            fixed4 _ShadowTint;
            fixed4 _RimColor;
            float _ShadeShift;
            float _ShadeFeather;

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
                float3 worldViewDir : TEXCOORD2;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _BaseMap);
                float3 worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.worldViewDir = normalize(_WorldSpaceCameraPos.xyz - worldPos);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 tex = tex2D(_BaseMap, i.uv);
                fixed3 albedo = tex.rgb * _BaseColor.rgb * _Color.rgb;

                float3 N = normalize(i.worldNormal);
                float3 L = (_WorldSpaceLightPos0.w < 0.5 && dot(_WorldSpaceLightPos0.xyz, _WorldSpaceLightPos0.xyz) > 0.0001)
                    ? normalize(_WorldSpaceLightPos0.xyz)
                    : normalize(float3(0.45, 0.78, 0.42));
                float3 V = normalize(i.worldViewDir);

                // Soft 2-step MySEKAI pastel cel ramp
                float ndl = dot(N, L) * 0.5 + 0.5;
                float litFactor = smoothstep(0.46 + _ShadeShift - _ShadeFeather, 0.46 + _ShadeShift + _ShadeFeather, ndl);
                fixed3 shaded = albedo * lerp(_ShadowTint.rgb, fixed3(1.0, 1.0, 1.0), litFactor);

                // Gentle pastel rim highlight along silhouette
                float fresnel = pow(saturate(1.0 - abs(dot(N, V))), 3.5);
                shaded += _RimColor.rgb * (_RimColor.a * fresnel * (0.35 + 0.65 * litFactor));

                return fixed4(shaded, 1.0);
            }
            ENDCG
        }
    }
    Fallback "Universal Render Pipeline/Unlit"
}
