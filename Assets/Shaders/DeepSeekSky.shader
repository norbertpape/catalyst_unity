Shader "DeepSeek/Dusk Sky"
{
    Properties
    {
        _ZenithColor ("Zenith Color", Color) = (0.007, 0.021, 0.066, 1)
        _MidSkyColor ("Mid Sky Color", Color) = (0.133, 0.238, 0.392, 1)
        _HorizonColor ("Horizon Color", Color) = (0.914, 0.479, 0.253, 1)
        _GroundColor ("Ground Color", Color) = (0.014, 0.020, 0.040, 1)
        _GlowColor ("Sun Glow Color", Color) = (1.0, 0.665, 0.381, 1)
        _SunDirection ("Sun Direction", Vector) = (-0.522, 0.530, -0.668, 0)
        _GlowPower ("Glow Tightness", Range(2, 128)) = 28
        _GlowIntensity ("Glow Intensity", Range(0, 4)) = 0.55
        _SunIntensity ("Sun Disc Intensity", Range(0, 12)) = 3.2
        _HorizonBoost ("Horizon Warmth", Range(0, 1)) = 0.16
    }

    SubShader
    {
        Tags
        {
            "Queue" = "Background"
            "RenderType" = "Background"
            "PreviewType" = "Skybox"
        }
        Cull Off
        ZWrite Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            #include "UnityCG.cginc"

            half4 _ZenithColor;
            half4 _MidSkyColor;
            half4 _HorizonColor;
            half4 _GroundColor;
            half4 _GlowColor;
            float4 _SunDirection;
            float _GlowPower;
            float _GlowIntensity;
            float _SunIntensity;
            float _HorizonBoost;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 texcoord : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 direction : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.direction = v.texcoord;
                return o;
            }

            half4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float3 dir = normalize(i.direction);
                float elevation = dir.y;

                half3 upperSky = lerp(_HorizonColor.rgb, _MidSkyColor.rgb, smoothstep(0.0, 0.16, elevation));
                upperSky = lerp(upperSky, _ZenithColor.rgb, smoothstep(0.10, 0.62, elevation));
                half3 lowerSky = lerp(_HorizonColor.rgb, _GroundColor.rgb, smoothstep(0.0, 0.26, -elevation));
                half3 color = elevation >= 0.0 ? upperSky : lowerSky;

                float horizonBand = exp(-abs(elevation) * 14.0);
                color += _GlowColor.rgb * horizonBand * _HorizonBoost;

                float3 sunDirection = normalize(_SunDirection.xyz);
                float alignment = saturate(dot(dir, sunDirection));
                float glow = pow(alignment, _GlowPower) * _GlowIntensity;
                float disc = smoothstep(0.99945, 0.99985, alignment) * _SunIntensity;
                float horizonFade = saturate((elevation + 0.08) * 10.0);
                color += _GlowColor.rgb * (glow + disc) * horizonFade;

                return half4(color, 1.0);
            }
            ENDCG
        }
    }

    FallBack Off
}
