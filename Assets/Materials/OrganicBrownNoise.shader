Shader "Custom/URP/OrganicBrownNoise"
{
    Properties
    {
        _ColorDark      ("Dark Brown",      Color) = (0.10, 0.05, 0.02, 1)
        _ColorMid       ("Mid Brown",       Color) = (0.35, 0.20, 0.09, 1)
        _ColorLight     ("Light Brown",     Color) = (0.62, 0.40, 0.20, 1)
        _ColorHighlight ("Highlight Tan",   Color) = (0.85, 0.68, 0.45, 1)

        _Scale        ("Scale",           Float) = 3.0
        _Speed        ("Speed",           Float) = 0.15
        _WarpStrength ("Warp Strength",   Range(0, 4)) = 1.6
        _Contrast     ("Contrast",        Range(0.5, 3)) = 1.3
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry"
        }

        Pass
        {
            Name "Unlit"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _ColorDark;
                half4 _ColorMid;
                half4 _ColorLight;
                half4 _ColorHighlight;
                float _Scale;
                float _Speed;
                float _WarpStrength;
                float _Contrast;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float  fogFactor  : TEXCOORD1;
            };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.uv = IN.uv;
                OUT.fogFactor = ComputeFogFactor(OUT.positionCS.z);
                return OUT;
            }

            // ---------- Noise ----------

            float hash13(float3 p)
            {
                p = frac(p * 0.1031);
                p += dot(p, p.zyx + 31.32);
                return frac((p.x + p.y) * p.z);
            }

            // Smooth 3D value noise (z = time, so the pattern morphs instead of sliding)
            float noise3(float3 p)
            {
                float3 i = floor(p);
                float3 f = frac(p);
                f = f * f * f * (f * (f * 6.0 - 15.0) + 10.0); // quintic smoothing

                float n000 = hash13(i);
                float n100 = hash13(i + float3(1, 0, 0));
                float n010 = hash13(i + float3(0, 1, 0));
                float n110 = hash13(i + float3(1, 1, 0));
                float n001 = hash13(i + float3(0, 0, 1));
                float n101 = hash13(i + float3(1, 0, 1));
                float n011 = hash13(i + float3(0, 1, 1));
                float n111 = hash13(i + float3(1, 1, 1));

                return lerp(
                    lerp(lerp(n000, n100, f.x), lerp(n010, n110, f.x), f.y),
                    lerp(lerp(n001, n101, f.x), lerp(n011, n111, f.x), f.y),
                    f.z);
            }

            // Fractal Brownian motion, rotating each octave to hide grid alignment
            float fbm(float2 p, float t)
            {
                const float2x2 rot = float2x2(0.8, -0.6, 0.6, 0.8);
                float value = 0.0;
                float amp = 0.5;
                for (int i = 0; i < 5; i++)
                {
                    value += amp * noise3(float3(p, t));
                    p = mul(rot, p) * 2.02 + 17.3;
                    t *= 1.25;
                    amp *= 0.5;
                }
                return value; // roughly 0..0.97
            }

            // Domain-warped fbm: noise fed into noise gives the swirly, organic look
            float organic(float2 p, float t)
            {
                float2 q = float2(fbm(p, t),
                                  fbm(p + float2(5.2, 1.3), t));

                float2 r = float2(fbm(p + _WarpStrength * q + float2(1.7, 9.2), t * 1.3),
                                  fbm(p + _WarpStrength * q + float2(8.3, 2.8), t * 1.3));

                return fbm(p + _WarpStrength * r, t);
            }

            half3 brownRamp(float v)
            {
                half3 c = lerp(_ColorDark.rgb,  _ColorMid.rgb,       smoothstep(0.00, 0.35, v));
                c       = lerp(c,               _ColorLight.rgb,     smoothstep(0.30, 0.65, v));
                c       = lerp(c,               _ColorHighlight.rgb, smoothstep(0.65, 0.95, v));
                return c;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float t = _Time.y * _Speed;
                float n = organic(IN.uv * _Scale, t);

                // Contrast around the middle of the range
                n = saturate((n - 0.5) * _Contrast + 0.5);

                half3 col = brownRamp(n);
                col = MixFog(col, IN.fogFactor);
                return half4(col, 1);
            }
            ENDHLSL
        }
    }
}
