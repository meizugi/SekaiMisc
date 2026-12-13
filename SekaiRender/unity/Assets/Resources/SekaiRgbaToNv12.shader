Shader "Hidden/SekaiRgbaToNv12"
{
    Properties
    {
        _MainTex ("Source", 2D) = "black" {}
        _SrcWidth ("Source Width", Float) = 1920
        _SrcHeight ("Source Height", Float) = 1080
        _SrcFlipY ("Flip Y", Float) = 1
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        Cull Off
        ZWrite Off
        ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _SrcWidth;
            float _SrcHeight;
            float _SrcFlipY;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            float3 sampleSrc(float px, float pyFromTop)
            {
                float u = (px + 0.5) / _SrcWidth;
                float vTop = (pyFromTop + 0.5) / _SrcHeight;
                float v = (_SrcFlipY > 0.5) ? (1.0 - vTop) : vTop;
                return saturate(tex2Dlod(_MainTex, float4(u, v, 0.0, 0.0)).rgb);
            }

            // ITU-R BT.601 limited range ([16..235] Y, [16..240] UV) matching FFmpeg swscale rgba -> yuv420p
            float calcY(float3 rgb)
            {
                return saturate((65.738 * rgb.r + 129.057 * rgb.g + 25.064 * rgb.b + 16.0) / 255.0);
            }

            float2 calcUV(float3 rgb)
            {
                float u = (-37.945 * rgb.r - 74.494 * rgb.g + 112.439 * rgb.b + 128.0) / 255.0;
                float v = (112.439 * rgb.r - 94.154 * rgb.g - 18.285 * rgb.b + 128.0) / 255.0;
                return float2(saturate(u), saturate(v));
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float packedW = _SrcWidth * 0.25;
                float packedH = _SrcHeight * 1.5;
                float ox = floor(clamp(i.uv.x * packedW, 0.0, packedW - 1.0));
                float oy = floor(clamp(i.uv.y * packedH, 0.0, packedH - 1.0));
                float xBase = ox * 4.0;

                if (oy < _SrcHeight)
                {
                    float y0 = calcY(sampleSrc(xBase, oy));
                    float y1 = calcY(sampleSrc(xBase + 1.0, oy));
                    float y2 = calcY(sampleSrc(xBase + 2.0, oy));
                    float y3 = calcY(sampleSrc(xBase + 3.0, oy));
                    return float4(y0, y1, y2, y3);
                }

                float cy = oy - _SrcHeight;
                float sy0 = cy * 2.0;
                float sy1 = min(sy0 + 1.0, _SrcHeight - 1.0);
                float3 b0 = 0.25 * (
                    sampleSrc(xBase, sy0) + sampleSrc(xBase + 1.0, sy0) +
                    sampleSrc(xBase, sy1) + sampleSrc(xBase + 1.0, sy1)
                );
                float3 b1 = 0.25 * (
                    sampleSrc(xBase + 2.0, sy0) + sampleSrc(xBase + 3.0, sy0) +
                    sampleSrc(xBase + 2.0, sy1) + sampleSrc(xBase + 3.0, sy1)
                );
                float2 uv0 = calcUV(b0);
                float2 uv1 = calcUV(b1);
                return float4(uv0.x, uv0.y, uv1.x, uv1.y);
            }
            ENDCG
        }
    }
}
