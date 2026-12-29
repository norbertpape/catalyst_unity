Shader "SplatXR/GrassSplatShader_GPU"
{
    Properties
    {
        _ScaleFactor ("Scale Factor", Float) = 1.0
        _ColorTint ("Color Tint", Color) = (1,1,1,1)
        _Brightness ("Brightness", Range(0,3)) = 1
        _Contrast ("Contrast", Range(0,3)) = 1
        _Saturation ("Saturation", Range(0,3)) = 1
        _Temperature ("Temperature", Range(-1,1)) = 0
        _Transparency ("Transparency", Range(0,1)) = 1
        _MaxSplatRadius ("Max Splat Radius (pixels)", Float) = 512
        [Header(ASC CDL Color Correction)]
        _ASC_CDL_Slope ("ASC-CDL Slope (RGB)", Vector) = (1,1,1,0)
        _ASC_CDL_Offset ("ASC-CDL Offset (RGB)", Vector) = (0,0,0,0)
        _ASC_CDL_Power ("ASC-CDL Power (RGB)", Vector) = (1,1,1,0)
        _ASC_CDL_Enable ("Enable ASC-CDL", Float) = 0
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            Name "GrassForward"
            Tags { "LightMode"="SRPDefaultUnlit" }
            ZWrite Off
            ZTest Less
            Cull Off
            Blend One OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile _ STEREO_INSTANCING_ON STEREO_MULTIVIEW_ON
            #include "UnityCG.cginc"

            #define SQRT8 2.8284271247461903

            StructuredBuffer<float3> _Positions;
            StructuredBuffer<float3> _Colors;
            StructuredBuffer<float> _Opacities;
            StructuredBuffer<float3> _Cov0_3;
            StructuredBuffer<float3> _Cov3_6;
            StructuredBuffer<uint> _SortedIndices;
            StructuredBuffer<float4> _GrassWindData;

            float _ScaleFactor;
            float4 _ColorTint;
            float _Brightness;
            float _Contrast;
            float _Saturation;
            float _Temperature;
            float _Transparency;
            float _MaxSplatRadius;
            float4 _ASC_CDL_Slope;
            float4 _ASC_CDL_Offset;
            float4 _ASC_CDL_Power;
            float _ASC_CDL_Enable;
            float4 _GrassWindDirection;
            float _GrassWindTime;
            float _GrassWindStrength;
            float _GrassWindSpeed;
            float _GrassWindSpatial;
            float _GrassWindFlutter;
            float _GrassWindBendPower;

            struct appdata
            {
                uint vertexID : SV_VertexID;
                uint instanceID : SV_InstanceID;
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float4 colorOpacity : TEXCOORD0;
                float2 vpositionScaled : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float2 GetCorner(uint cornerID)
            {
                return float2((cornerID & 1) ? 1.0 : -1.0, (cornerID & 2) ? 1.0 : -1.0);
            }

            float3 applyASC_CDL(float3 color, float3 slope, float3 offset, float3 power)
            {
                color = saturate(color);
                float3 result = max(color * slope + offset, 0.0001);
                return saturate(pow(result, power));
            }

            float3 gradeColor(float3 color)
            {
                if (_ASC_CDL_Enable > 0.5)
                    color = applyASC_CDL(color, _ASC_CDL_Slope.rgb, _ASC_CDL_Offset.rgb, _ASC_CDL_Power.rgb);

                // Procedural buffers store linear colours directly.
                color *= _ColorTint.rgb;
                float3 temperatureShift = lerp(float3(1,1,1),
                    _Temperature > 0 ? float3(1.0,0.9,0.8) : float3(0.8,0.9,1.0), abs(_Temperature));
                color *= temperatureShift;
                float luminance = dot(color, float3(0.2126, 0.7152, 0.0722));
                color = lerp(luminance.xxx, color, _Saturation);
                return ((color - 0.5) * _Contrast + 0.5) * _Brightness;
            }

            float3 RotateAroundAxis(float3 value, float3 axis, float sine, float cosine)
            {
                return value * cosine + cross(axis, value) * sine + axis * dot(axis, value) * (1.0 - cosine);
            }

            float3x3 BuildCovariance(float3 cov0_3, float3 cov3_6)
            {
                return float3x3(
                    cov0_3.x, cov0_3.y, cov0_3.z,
                    cov0_3.y, cov3_6.x, cov3_6.y,
                    cov0_3.z, cov3_6.y, cov3_6.z);
            }

            v2f vert(appdata v)
            {
                UNITY_SETUP_INSTANCE_ID(v);
                v2f o;
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                uint cornerID = v.vertexID;
                #if defined(STEREO_INSTANCING_ON)
                    uint splatID = v.instanceID >> 1;
                #else
                    uint splatID = v.instanceID;
                #endif

                uint gaussianID = _SortedIndices[splatID];
                float3 centerPos = _Positions[gaussianID];
                float3 color = _Colors[gaussianID];
                float opacity = _Opacities[gaussianID];
                float3x3 Vrk = BuildCovariance(_Cov0_3[gaussianID], _Cov3_6[gaussianID]);

                float4 wind = _GrassWindData[gaussianID];
                float bendT = saturate(wind.w);
                if (bendT > 0.0001)
                {
                    float2 windXZ = _GrassWindDirection.xz;
                    float windLength = max(length(windXZ), 0.0001);
                    windXZ /= windLength;

                    // Rotate each blade segment around its root. The rotation
                    // angle grows with height along the blade, so rest curves
                    // stay rooted while the upper splats bend downwind.
                    float3 windOS = normalize(mul((float3x3)unity_WorldToObject, float3(windXZ.x, 0.0, windXZ.y)));
                    float3 up = float3(0.0, 1.0, 0.0);
                    float3 bendAxis = cross(up, windOS);
                    float axisLength = length(bendAxis);
                    bendAxis = axisLength > 0.0001 ? bendAxis / axisLength : float3(1.0, 0.0, 0.0);

                    float phase = dot(wind.xz, windXZ) * _GrassWindSpatial + wind.x * 0.31 + wind.z * 0.17;
                    float windTime = _GrassWindTime * _GrassWindSpeed;
                    float gust = (
                        sin(windTime + phase) +
                        0.38 * sin(windTime * 1.73 + phase * 1.9 + 1.3) +
                        0.18 * sin(windTime * 0.53 + phase * 0.7 + 0.4)) / 1.56;
                    float flutter = sin(windTime * 2.35 + wind.x * 4.1 + wind.z * 5.3 + bendT * 2.4) * _GrassWindFlutter;
                    float bendAngle = (gust * _GrassWindStrength + flutter) * pow(bendT, _GrassWindBendPower);
                    float sine = sin(bendAngle);
                    float cosine = cos(bendAngle);

                    float3 root = wind.xyz;
                    centerPos = root + RotateAroundAxis(centerPos - root, bendAxis, sine, cosine);

                    float3 rx = RotateAroundAxis(float3(1.0, 0.0, 0.0), bendAxis, sine, cosine);
                    float3 ry = RotateAroundAxis(float3(0.0, 1.0, 0.0), bendAxis, sine, cosine);
                    float3 rz = RotateAroundAxis(float3(0.0, 0.0, 1.0), bendAxis, sine, cosine);
                    float3x3 rotation = float3x3(
                        rx.x, ry.x, rz.x,
                        rx.y, ry.y, rz.y,
                        rx.z, ry.z, rz.z);
                    Vrk = mul(mul(rotation, Vrk), transpose(rotation));
                }

                float2 corner = GetCorner(cornerID);
                o.vertex = float4(0.0, 0.0, 2.0, 1.0);
                o.vpositionScaled = SQRT8 * corner;
                o.colorOpacity = float4(0.0, 0.0, 0.0, opacity * _Transparency);
                if (o.colorOpacity.a < 1.0 / 255.0) return o;

                float4 worldCenter = mul(UNITY_MATRIX_M, float4(centerPos * _ScaleFactor, 1.0));
                float4 viewCenter = mul(UNITY_MATRIX_V, worldCenter);
                float4 clipCenter = mul(UNITY_MATRIX_P, viewCenter);
                float clip = 1.2 * clipCenter.w;
                if (clipCenter.z < -clip || clipCenter.x < -clip || clipCenter.x > clip ||
                    clipCenter.y < -clip || clipCenter.y > clip) return o;

                float focal = 0.5 * _ScreenParams.y * UNITY_MATRIX_P._m11;
                float3x3 MV = mul((float3x3)UNITY_MATRIX_V, (float3x3)UNITY_MATRIX_M);
                float invZ = 1.0 / viewCenter.z;
                float s = invZ * invZ;
                float3 J0 = float3(focal * invZ, 0.0, -(focal * viewCenter.x) * s);
                float3 J1 = float3(0.0, focal * invZ, -(focal * viewCenter.y) * s);
                float3 T0 = mul(J0, MV);
                float3 T1 = mul(J1, MV);
                float3 VrkT0 = mul(Vrk, T0);
                float3 VrkT1 = mul(Vrk, T1);
                float scale2 = _ScaleFactor * _ScaleFactor;
                float a = dot(T0, VrkT0) * scale2 + 0.3;
                float b = dot(T0, VrkT1) * scale2;
                float d = dot(T1, VrkT1) * scale2 + 0.3;
                float D = a * d - b * b;
                float traceOver2 = 0.5 * (a + d);
                float term2 = sqrt(max(0.1, traceOver2 * traceOver2 - D));
                float eigenValue1 = traceOver2 + term2;
                float eigenValue2 = traceOver2 - term2;
                if (eigenValue2 <= 0.0) return o;

                float2 eigenVector1 = normalize(float2(b, eigenValue1 - a));
                float2 eigenVector2 = float2(eigenVector1.y, -eigenVector1.x);
                float len1 = SQRT8 * sqrt(eigenValue1);
                float shrink = min(1.0, _MaxSplatRadius / max(len1, 0.0001));
                float2 basisVector1 = eigenVector1 * len1 * shrink;
                float2 basisVector2 = eigenVector2 * SQRT8 * sqrt(eigenValue2) * shrink;
                float pixelToView = viewCenter.z / focal;
                float2 viewOffset = (corner.x * basisVector1 + corner.y * basisVector2) * pixelToView;

                o.vertex = clipCenter
                    + UNITY_MATRIX_P._m00_m10_m20_m30 * viewOffset.x
                    + UNITY_MATRIX_P._m01_m11_m21_m31 * viewOffset.y;
                o.colorOpacity.rgb = gradeColor(color);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float A = dot(i.vpositionScaled, i.vpositionScaled);
                if (A > 8.0) discard;
                float opacity = exp(-0.5 * A) * i.colorOpacity.a;
                return fixed4(i.colorOpacity.rgb * opacity, opacity * opacity);
            }
            ENDHLSL
        }
    }
}
