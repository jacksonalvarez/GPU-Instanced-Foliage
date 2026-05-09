// GPU Foliage — Grass Instanced (HDRP)
// Requires: High Definition Render Pipeline 14.x+
// Features: GPU instancing, 3-tier LOD, dual-palette color, HSV variation,
//           wind (two-octave), analytical + ComputeRT interaction bending.
Shader "Custom/Grass Instanced"
{
    Properties
    {
        _BaseMap ("Grass Texture", 2D) = "white" {}
        _Cutoff ("Alpha Clip Threshold", Range(0, 1)) = 0.45

        [Header(Color)]
        _TopColor ("Top Color", Color) = (0.45, 0.75, 0.2, 1)
        _BottomColor ("Bottom Color", Color) = (0.1, 0.25, 0.05, 1)
        _ColorVariation ("Color Variation Strength", Range(0, 0.5)) = 0.15
        _ColorNoiseScale ("Color Noise Scale", Range(0.01, 2)) = 0.3

        [Header(Enhanced Color)]
        _AltTopColor ("Alt Top Color", Color) = (0.3, 0.65, 0.15, 1)
        _AltBottomColor ("Alt Bottom Color", Color) = (0.08, 0.2, 0.04, 1)
        _PaletteMix ("Palette Blend Noise Scale", Range(0.01, 1)) = 0.15
        _HueShift ("Hue Shift Range", Range(0, 0.3)) = 0.05
        _SaturationRange ("Saturation Variation", Range(0, 0.5)) = 0.1
        _BrightnessRange ("Brightness Variation", Range(0, 0.5)) = 0.08
        _ColorRamp ("Color Ramp (optional)", 2D) = "white" {}
        _UseColorRamp ("Use Color Ramp", Range(0, 1)) = 0

        [Header(Interaction)]
        _InteractionBendStrength ("Interaction Bend Strength", Range(0, 5)) = 1.8
        _InteractionFlatten ("Interaction Flatten Amount", Range(0, 1)) = 0.75
        _InteractionSquashPow ("Squash Curve Power", Range(0.5, 4)) = 1.5
        _InteractionRecoveryEdge ("Recovery Edge Softness", Range(0.01, 0.5)) = 0.2
        _TrampleColor ("Trampled Color Tint", Color) = (0.12, 0.18, 0.04, 1)
        _TrampleAO ("Trampled Ambient Occlusion", Range(0, 1)) = 0.4
        _WindInteractionSuppress ("Wind Suppression by Interaction", Range(0, 1)) = 0.85
        _InteractionRimLight ("Interaction Rim Highlight", Range(0, 1)) = 0.3

        [Header(Wind)]
        _WindStrength ("Wind Strength", Range(0, 3)) = 0.5
        _WindSpeed ("Wind Speed", Range(0, 8)) = 2.0
        _WindScale ("Wind Noise Scale", Range(0.01, 1)) = 0.12
        _WindDirection ("Wind Direction (XZ)", Vector) = (1, 0, 0.5, 0)
        _WindGustStrength ("Gust Strength", Range(0, 2)) = 0.3
        _WindGustSpeed ("Gust Speed", Range(0, 3)) = 0.4
        _WindGustScale ("Gust Scale", Range(0.001, 0.1)) = 0.02

        [Header(LOD and Distance)]
        _MaxDrawDistance ("Max Draw Distance", Range(10, 2000)) = 1000
        _FadeStartDistance ("Fade Start Distance", Range(5, 2000)) = 800
        _LODMidDistance ("LOD Mid Distance", Range(5, 300)) = 50
        [Toggle] _LODDebug ("LOD Debug Colors", Float) = 0
        [Toggle] _DebugSolid ("Debug: Render Solid Green", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderType"     = "TransparentCutout"
            "Queue"          = "AlphaTest"
            "RenderPipeline" = "HDRenderPipeline"
        }

        // ── Shared CBUFFER macro to avoid repetition across passes ──
        // (ShaderLab requires each HLSLPROGRAM block to be self-contained,
        //  so we repeat the cbuffer in each pass below.)

        // ════════════════════════════════════════════════════════════════
        // Pass 1 — Depth Prepass
        // ════════════════════════════════════════════════════════════════
        Pass
        {
            Name "DepthForwardOnly"
            Tags { "LightMode" = "DepthForwardOnly" }

            ZWrite On
            ZTest LEqual
            Cull Off
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex   depthVert
            #pragma fragment depthFrag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
            #include "Packages/com.unity.render-pipelines.high-definition/Runtime/ShaderLibrary/ShaderVariables.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                half   _Cutoff;
                half4  _TopColor;           half4 _BottomColor;
                half   _ColorVariation;     half  _ColorNoiseScale;
                half4  _AltTopColor;        half4 _AltBottomColor;
                half   _PaletteMix;         half  _HueShift;
                half   _SaturationRange;    half  _BrightnessRange;
                half   _UseColorRamp;
                float  _InteractionBendStrength;  float _InteractionFlatten;
                float  _InteractionSquashPow;     float _InteractionRecoveryEdge;
                half4  _TrampleColor;       half  _TrampleAO;
                float  _WindInteractionSuppress;  half  _InteractionRimLight;
                float  _WindStrength;  float _WindSpeed;  float _WindScale;
                float4 _WindDirection; float _WindGustStrength;
                float  _WindGustSpeed; float _WindGustScale;
                float  _MaxDrawDistance;  float _FadeStartDistance;
                float  _LODMidDistance;   float _LODDebug;
            CBUFFER_END

            TEXTURE2D(_BaseMap);           SAMPLER(sampler_BaseMap);
            TEXTURE2D(_GrassInteractionTex); SAMPLER(sampler_GrassInteractionTex);

            float  _GrassInteractionMode;
            float  _GrassInteractorCount;
            float4 _GrassInteractorPositions[64];
            float4 _GrassInteractorData[64];
            float4 _GrassInteractionParams;

            UNITY_INSTANCING_BUFFER_START(Props)
                UNITY_DEFINE_INSTANCED_PROP(half4, _InstanceColor)
            UNITY_INSTANCING_BUFFER_END(Props)

            // ── Noise ──
            float hash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
            float valueNoise(float2 p)
            {
                float2 i = floor(p), f = frac(p); f = f * f * (3.0 - 2.0 * f);
                float a = hash(i), b = hash(i + float2(1,0)), c = hash(i + float2(0,1)), d = hash(i + float2(1,1));
                return lerp(lerp(a,b,f.x), lerp(c,d,f.x), f.y);
            }

            // ── Wind ──
            float3 computeWind(float3 wp, float h)
            {
                float2 wd = normalize(_WindDirection.xz + 1e-4);
                float n1 = valueNoise(wp.xz * _WindScale      + _Time.y * _WindSpeed      * wd) * 2.0 - 1.0;
                float n2 = valueNoise(wp.xz * _WindGustScale  + _Time.y * _WindGustSpeed  * wd) * 2.0 - 1.0;
                float w  = n1 * _WindStrength + n2 * _WindGustStrength;
                float mask = h * h;
                float3 o = float3(wd.x, 0, wd.y) * w * mask;
                o.y = -abs(w) * mask * 0.15;
                return o;
            }

            // ── Interaction ──
            float4 sampleInteraction(float3 worldPos, float bladeSeed)
            {
                float4 result = 0;
                float rs = lerp(0.85, 1.15, bladeSeed);
                float ss = lerp(0.85, 1.0,  frac(bladeSeed * 7.31));
                if (_GrassInteractionMode > 0.5 && _GrassInteractionMode < 1.5)
                {
                    float3 push = 0; float str = 0; int n = (int)_GrassInteractorCount;
                    for (int i = 0; i < n; i++)
                    {
                        float3 ip = _GrassInteractorPositions[i].xyz;
                        float  ir = max(_GrassInteractorPositions[i].w, 0.01) * rs;
                        float2 tv = worldPos.xz - ip.xz; float d = length(tv);
                        if (d >= ir) continue;
                        float t = d / ir;
                        float s = _GrassInteractorData[i].y
                                * max(1.0 - smoothstep(0.0, 0.3, t), pow(1.0 - t, 3.0))
                                * smoothstep(1.0, 1.0 - _InteractionRecoveryEdge, t) * ss;
                        push.xz += ((d > 0.05) ? normalize(tv) : float2(1, 0)) * s;
                        str = max(str, s);
                    }
                    result = float4(push.x, 0, push.z, str);
                }
                if (_GrassInteractionMode > 1.5)
                {
                    float2 uv = (worldPos.xz - _GrassInteractionParams.xy) * _GrassInteractionParams.z;
                    if (all(uv >= 0) && all(uv <= 1))
                    {
                        float4 rt = SAMPLE_TEXTURE2D_LOD(_GrassInteractionTex, sampler_GrassInteractionTex, uv, 0);
                        result = float4(rt.r, 0, rt.g, rt.b) * ss;
                    }
                }
                return result;
            }

            // ── Apply full vertex displacement (wind + interaction) ──
            float3 displaceVertex(float3 worldPos, float h, float bladeSeed)
            {
                float4 interaction  = sampleInteraction(worldPos, bladeSeed);
                float  interactMask = h * h;
                float  squash       = pow(saturate(interaction.w), _InteractionSquashPow);
                float  effSquash    = saturate(squash * lerp(0.92, 1.08, bladeSeed));
                float  windSuppress = 1.0 - effSquash * _WindInteractionSuppress * interactMask;
                worldPos += computeWind(worldPos, h) * windSuppress;
                float3 push  = float3(interaction.x, 0, interaction.z) * _InteractionBendStrength * interactMask;
                push.y      -= sin(effSquash * 1.5707963) * _InteractionFlatten * interactMask * 2.0;
                push.xz     *= 1.0 + effSquash * interactMask * 0.35;
                return worldPos + push;
            }

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float  distFade   : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings depthVert(Attributes IN)
            {
                Varyings OUT; ZERO_INITIALIZE(Varyings, OUT);
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_TRANSFER_INSTANCE_ID(IN, OUT);

                float  h  = saturate(IN.uv.y);
                float3 wp = TransformObjectToWorld(IN.positionOS.xyz);

                // Use XZ-only distance so camera altitude (Y) doesn't clip grass when viewed from above.
                // This matches the C# chunk culling which also uses 2D XZ distance.
                float dist     = length(wp.xz - _WorldSpaceCameraPos.xz);
                float fade     = 1.0 - saturate((dist - _FadeStartDistance) / max(_MaxDrawDistance - _FadeStartDistance, 0.01));
                OUT.distFade   = fade;

                if (fade > 0.001)
                {
                    float3 root     = float3(UNITY_MATRIX_M[0][3], UNITY_MATRIX_M[1][3], UNITY_MATRIX_M[2][3]);
                    float  bladeSeed = frac(sin(dot(root.xz, float2(12.9898, 78.233))) * 43758.5453);
                    wp = displaceVertex(wp, h, bladeSeed);
                }

                OUT.positionCS = TransformWorldToHClip(wp);
                OUT.uv         = TRANSFORM_TEX(IN.uv, _BaseMap);
                return OUT;
            }

            void depthFrag(Varyings IN)
            {
                UNITY_SETUP_INSTANCE_ID(IN);
                clip(IN.distFade - 0.001);
                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, IN.uv);
                clip(tex.a - lerp(_Cutoff + 0.3, _Cutoff, IN.distFade));
            }
            ENDHLSL
        }

        // ════════════════════════════════════════════════════════════════
        // Pass 2 — Forward Lit
        // ════════════════════════════════════════════════════════════════
        Pass
        {
            Name "ForwardOnly"
            Tags { "LightMode" = "ForwardOnly" }

            Cull Off
            ZTest LEqual
            ZWrite On
            ColorMask RGB        // never touch HDRP's framebuffer alpha (used internally for TAA etc.)
            // AlphaToMask removed: requires MSAA which HDRP disables by default;
            // without MSAA coverage samples it silently discards all fragments.

            HLSLPROGRAM
            #pragma vertex   vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
            #include "Packages/com.unity.render-pipelines.high-definition/Runtime/ShaderLibrary/ShaderVariables.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/SphericalHarmonics.hlsl"
            // LightDefinition.cs.hlsl removed: _DirectionalLightDatas is an HDRP internal
            // structured buffer not guaranteed to be bound for Graphics.DrawMeshInstanced.

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                half   _Cutoff;
                half4  _TopColor;           half4 _BottomColor;
                half   _ColorVariation;     half  _ColorNoiseScale;
                half4  _AltTopColor;        half4 _AltBottomColor;
                half   _PaletteMix;         half  _HueShift;
                half   _SaturationRange;    half  _BrightnessRange;
                half   _UseColorRamp;
                float  _InteractionBendStrength;  float _InteractionFlatten;
                float  _InteractionSquashPow;     float _InteractionRecoveryEdge;
                half4  _TrampleColor;       half  _TrampleAO;
                float  _WindInteractionSuppress;  half  _InteractionRimLight;
                float  _WindStrength;  float _WindSpeed;  float _WindScale;
                float4 _WindDirection; float _WindGustStrength;
                float  _WindGustSpeed; float _WindGustScale;
                float  _MaxDrawDistance;  float _FadeStartDistance;
                float  _LODMidDistance;   float _LODDebug;
                float  _DebugSolid;
            CBUFFER_END

            TEXTURE2D(_BaseMap);             SAMPLER(sampler_BaseMap);
            TEXTURE2D(_ColorRamp);           SAMPLER(sampler_ColorRamp);
            TEXTURE2D(_GrassInteractionTex); SAMPLER(sampler_GrassInteractionTex);

            float  _GrassInteractionMode;
            float  _GrassInteractorCount;
            float4 _GrassInteractorPositions[64];
            float4 _GrassInteractorData[64];
            float4 _GrassInteractionParams;

            UNITY_INSTANCING_BUFFER_START(Props)
                UNITY_DEFINE_INSTANCED_PROP(half4, _InstanceColor)
            UNITY_INSTANCING_BUFFER_END(Props)

            // Set from GrassSystem.cs each frame via Shader.SetGlobalVector.
            // Replaces _DirectionalLightDatas which requires HDRP's render graph to be active.
            float4 _GrassSunDirection;  // world-space direction toward the sun
            float4 _GrassSunColor;      // rgb = color * intensity

            // ── Noise ──
            float hash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
            float valueNoise(float2 p)
            {
                float2 i = floor(p), f = frac(p); f = f * f * (3.0 - 2.0 * f);
                float a = hash(i), b = hash(i + float2(1,0)), c = hash(i + float2(0,1)), d = hash(i + float2(1,1));
                return lerp(lerp(a,b,f.x), lerp(c,d,f.x), f.y);
            }

            // ── Wind ──
            float3 computeWind(float3 wp, float h)
            {
                float2 wd = normalize(_WindDirection.xz + 1e-4);
                float n1 = valueNoise(wp.xz * _WindScale     + _Time.y * _WindSpeed     * wd) * 2.0 - 1.0;
                float n2 = valueNoise(wp.xz * _WindGustScale + _Time.y * _WindGustSpeed * wd) * 2.0 - 1.0;
                float w  = n1 * _WindStrength + n2 * _WindGustStrength;
                float mask = h * h;
                float3 o = float3(wd.x, 0, wd.y) * w * mask;
                o.y = -abs(w) * mask * 0.15;
                return o;
            }

            // ── HSV helpers ──
            half3 rgb2hsv(half3 c)
            {
                half4 K = half4(0.0, -1.0/3.0, 2.0/3.0, -1.0);
                half4 p = lerp(half4(c.bg, K.wz), half4(c.gb, K.xy), step(c.b, c.g));
                half4 q = lerp(half4(p.xyw, c.r), half4(c.r, p.yzx), step(p.x, c.r));
                half  d = q.x - min(q.w, q.y);
                return half3(abs(q.z + (q.w - q.y) / (6.0 * d + 1e-10)), d / (q.x + 1e-10), q.x);
            }
            half3 hsv2rgb(half3 c)
            {
                half4 K = half4(1.0, 2.0/3.0, 1.0/3.0, 3.0);
                half3 p = abs(frac(c.xxx + K.xyz) * 6.0 - K.www);
                return c.z * lerp(K.xxx, saturate(p - K.xxx), c.y);
            }

            // ── Interaction ──
            float4 sampleInteraction(float3 worldPos, float bladeSeed)
            {
                float4 result = 0;
                float rs = lerp(0.85, 1.15, bladeSeed);
                float ss = lerp(0.85, 1.0,  frac(bladeSeed * 7.31));
                if (_GrassInteractionMode > 0.5 && _GrassInteractionMode < 1.5)
                {
                    float3 push = 0; float str = 0; int n = (int)_GrassInteractorCount;
                    for (int i = 0; i < n; i++)
                    {
                        float3 ip  = _GrassInteractorPositions[i].xyz;
                        float  ir  = max(_GrassInteractorPositions[i].w, 0.01) * rs;
                        float  iStr = _GrassInteractorData[i].y;
                        float2 iVel = _GrassInteractorData[i].zw;
                        float2 tv   = worldPos.xz - ip.xz;
                        float  d    = length(tv);
                        if (d >= ir) continue;
                        float t = d / ir;
                        float s = iStr
                                * max(1.0 - smoothstep(0.0, 0.3, t), pow(1.0 - t, 3.0))
                                * smoothstep(1.0, 1.0 - _InteractionRecoveryEdge, t) * ss;
                        float2 radial    = (d > 0.05) ? normalize(tv) : float2(1, 0);
                        float  speed     = length(iVel);
                        float2 vel       = (speed > 0.1) ? normalize(iVel) : radial;
                        float2 pd        = normalize(lerp(radial, vel, saturate(speed * 0.2)));
                        push.xz += pd * s * (1.0 + saturate(speed * 0.1) * 0.8);
                        str = max(str, s);
                    }
                    result = float4(push.x, 0, push.z, str);
                }
                if (_GrassInteractionMode > 1.5)
                {
                    float2 uv = (worldPos.xz - _GrassInteractionParams.xy) * _GrassInteractionParams.z;
                    if (all(uv >= 0) && all(uv <= 1))
                    {
                        float4 rt = SAMPLE_TEXTURE2D_LOD(_GrassInteractionTex, sampler_GrassInteractionTex, uv, 0);
                        result = float4(rt.r, 0, rt.g, rt.b) * ss;
                    }
                }
                return result;
            }

            // ── SH ambient from HDRP probe ──
            float3 SampleAmbientProbe(float3 normalWS)
            {
                float4 SHCoeffs[7];
                SHCoeffs[0] = unity_SHAr; SHCoeffs[1] = unity_SHAg; SHCoeffs[2] = unity_SHAb;
                SHCoeffs[3] = unity_SHBr; SHCoeffs[4] = unity_SHBg; SHCoeffs[5] = unity_SHBb;
                SHCoeffs[6] = unity_SHC;
                return max(SampleSH9(SHCoeffs, normalWS), 0.0);
            }

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS  : SV_POSITION;
                float2 uv          : TEXCOORD0;
                float3 positionWS  : TEXCOORD1;
                float3 normalWS    : TEXCOORD2;
                float  heightMask  : TEXCOORD3;
                float  distFade    : TEXCOORD4;
                float  interactStr : TEXCOORD5;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings vert(Attributes IN)
            {
                Varyings OUT; ZERO_INITIALIZE(Varyings, OUT);
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_TRANSFER_INSTANCE_ID(IN, OUT);

                float  h  = saturate(IN.uv.y);
                float3 wp = TransformObjectToWorld(IN.positionOS.xyz);

                // Use XZ-only distance so camera altitude (Y) doesn't clip grass when viewed from above.
                // This matches the C# chunk culling which also uses 2D XZ distance.
                float dist = length(wp.xz - _WorldSpaceCameraPos.xz);
                float fade = 1.0 - saturate((dist - _FadeStartDistance) / max(_MaxDrawDistance - _FadeStartDistance, 0.01));
                OUT.distFade = fade;

                if (fade <= 0.001)
                {
                    // Push off-screen with valid w so the rasteriser produces no pixels
                    // (w=0 is a clip-space singularity that can produce GPU artefacts)
                    OUT.positionCS = float4(10000, 10000, 10000, 1);
                    return OUT;
                }

                float3 root      = float3(UNITY_MATRIX_M[0][3], UNITY_MATRIX_M[1][3], UNITY_MATRIX_M[2][3]);
                float  bladeSeed = frac(sin(dot(root.xz, float2(12.9898, 78.233))) * 43758.5453);

                float4 interaction  = sampleInteraction(wp, bladeSeed);
                float  interactMask = h * h;
                float  interactStr  = saturate(interaction.w);
                float  squash       = pow(interactStr, _InteractionSquashPow);
                float  stagger      = lerp(0.92, 1.08, bladeSeed);
                float  effSquash    = saturate(squash * stagger);

                float windSuppress = 1.0 - effSquash * _WindInteractionSuppress * interactMask;
                wp += computeWind(wp, h) * windSuppress;

                float3 push  = float3(interaction.x, 0, interaction.z) * _InteractionBendStrength * interactMask;
                push.y      -= sin(effSquash * 1.5707963) * _InteractionFlatten * interactMask * 2.0;
                push.xz     *= 1.0 + effSquash * interactMask * 0.35;
                wp          += push;

                OUT.interactStr = interactStr;
                OUT.positionWS  = wp;
                OUT.positionCS  = TransformWorldToHClip(wp);

                float3 baseNormal = TransformObjectToWorldNormal(IN.normalOS);
                float  pushMag    = length(push.xz);
                if (pushMag > 0.01 && interactStr > 0.05)
                {
                    float3 pd       = normalize(float3(push.x, -0.5, push.z));
                    float  blend    = saturate(pushMag * 0.4) * interactMask;
                    baseNormal      = normalize(lerp(baseNormal, pd, blend));
                }
                OUT.normalWS  = baseNormal;
                OUT.uv        = TRANSFORM_TEX(IN.uv, _BaseMap);
                OUT.heightMask = h;
                return OUT;
            }

            half4 frag(Varyings IN, half facing : VFACE) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(IN);

                // Solid green debug mode: bypasses all lighting/alpha so you can confirm
                // the draw call reaches the screen regardless of texture/lighting issues.
                if (_DebugSolid > 0.5) return half4(0, 1, 0, 1);

                clip(IN.distFade - 0.001);

                half4 tex          = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, IN.uv);
                half  dynamicCutoff = lerp(_Cutoff + 0.3, _Cutoff, IN.distFade);
                clip(tex.a - dynamicCutoff);

                // ── Dual-palette vertical gradient ──
                half3 g1 = lerp(_BottomColor.rgb, _TopColor.rgb, IN.heightMask);
                half3 g2 = lerp(_AltBottomColor.rgb, _AltTopColor.rgb, IN.heightMask);
                float palSeed    = valueNoise(IN.positionWS.xz * _PaletteMix);
                half3 gradColor  = lerp(g1, g2, palSeed);

                if (_UseColorRamp > 0.5)
                {
                    half3 ramp  = SAMPLE_TEXTURE2D(_ColorRamp, sampler_ColorRamp, float2(palSeed, IN.heightMask)).rgb;
                    gradColor   = lerp(gradColor, ramp, _UseColorRamp);
                }

                // ── HSV-space variation ──
                float colorSeed = valueNoise(IN.positionWS.xz * _ColorNoiseScale);
                half3 hsv = rgb2hsv(gradColor);
                hsv.x  += (colorSeed - 0.5) * _HueShift;
                hsv.y   = saturate(hsv.y + (colorSeed - 0.5) * _SaturationRange);
                hsv.z   = saturate(hsv.z + (colorSeed - 0.5) * _BrightnessRange);
                half3 variedColor = hsv2rgb(hsv);
                half3 albedo = tex.rgb * (variedColor + (colorSeed - 0.5) * 2.0 * _ColorVariation);

                // Per-instance tint (flowers)
                half4 instColor = UNITY_ACCESS_INSTANCED_PROP(Props, _InstanceColor);
                albedo *= ((instColor.r + instColor.g + instColor.b) > 0.01) ? instColor.rgb : (half3)1;

                // ── HDRP Lighting ──
                float3 normal = normalize(IN.normalWS * (facing > 0 ? 1 : -1));

                // Ambient: HDRP sky probes are linear HDR — can return 2-6x in a bright sky.
                // Scale way down and clamp so it only fills in shadows, not dominates.
                float3 ambient  = saturate(SampleAmbientProbe(normal) * 0.2);

                float3 L        = normalize(_GrassSunDirection.xyz + float3(0, 1e-5, 0));
                // Sun color is also HDR; clamp to [0,1] per channel before use.
                float3 lightCol = saturate(_GrassSunColor.rgb);

                float  NdotL    = saturate(dot(normal, L));
                // Simple Lambertian + gentle ambient fill. No wrap floor — unlit = ambient only.
                float3 diffuse  = saturate(lightCol * NdotL + ambient);

                half3 finalColor = albedo * (half3)diffuse;

                // ── Interaction darkening + trampled color ──
                float trampleT   = saturate(IN.interactStr);
                finalColor      *= lerp(1.0, 1.0 - _TrampleAO, trampleT * trampleT);
                finalColor       = lerp(finalColor, _TrampleColor.rgb * max(diffuse, 0.2), trampleT * 0.5);

                // ── Rim highlight on interaction boundary ──
                float rimEdge  = abs(ddx(IN.interactStr)) + abs(ddy(IN.interactStr));
                float rim      = saturate(rimEdge * 10.0) * _InteractionRimLight * IN.heightMask * (1.0 - trampleT * 0.7);
                finalColor += (half3)(lightCol * rim * 0.4);

                // ── LOD debug ──
                if (_LODDebug > 0.5)
                {
                    float d = distance(IN.positionWS, _WorldSpaceCameraPos.xyz);
                    half3 tint = half3(0, 1, 0);
                    if (d > _LODMidDistance)    tint = half3(1, 1, 0);
                    if (d > _FadeStartDistance) tint = half3(1, 0, 0);
                    finalColor = lerp(finalColor, tint, 0.5);
                }

                return half4(finalColor, tex.a);
            }
            ENDHLSL
        }

        // ════════════════════════════════════════════════════════════════
        // Pass 3 — Shadow Caster
        // ════════════════════════════════════════════════════════════════
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            Cull Off
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex   shadowVert
            #pragma fragment shadowFrag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
            #include "Packages/com.unity.render-pipelines.high-definition/Runtime/ShaderLibrary/ShaderVariables.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                half   _Cutoff;
                half4  _TopColor;           half4 _BottomColor;
                half   _ColorVariation;     half  _ColorNoiseScale;
                half4  _AltTopColor;        half4 _AltBottomColor;
                half   _PaletteMix;         half  _HueShift;
                half   _SaturationRange;    half  _BrightnessRange;
                half   _UseColorRamp;
                float  _InteractionBendStrength;  float _InteractionFlatten;
                float  _InteractionSquashPow;     float _InteractionRecoveryEdge;
                half4  _TrampleColor;       half  _TrampleAO;
                float  _WindInteractionSuppress;  half  _InteractionRimLight;
                float  _WindStrength;  float _WindSpeed;  float _WindScale;
                float4 _WindDirection; float _WindGustStrength;
                float  _WindGustSpeed; float _WindGustScale;
                float  _MaxDrawDistance;  float _FadeStartDistance;
                float  _LODMidDistance;   float _LODDebug;
            CBUFFER_END

            TEXTURE2D(_BaseMap);           SAMPLER(sampler_BaseMap);
            TEXTURE2D(_GrassInteractionTex); SAMPLER(sampler_GrassInteractionTex);

            float  _GrassInteractionMode;
            float  _GrassInteractorCount;
            float4 _GrassInteractorPositions[64];
            float4 _GrassInteractorData[64];
            float4 _GrassInteractionParams;

            UNITY_INSTANCING_BUFFER_START(Props)
                UNITY_DEFINE_INSTANCED_PROP(half4, _InstanceColor)
            UNITY_INSTANCING_BUFFER_END(Props)

            float hash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
            float valueNoise(float2 p)
            {
                float2 i = floor(p), f = frac(p); f = f * f * (3.0 - 2.0 * f);
                float a = hash(i), b = hash(i + float2(1,0)), c = hash(i + float2(0,1)), d = hash(i + float2(1,1));
                return lerp(lerp(a,b,f.x), lerp(c,d,f.x), f.y);
            }

            float3 computeWind(float3 wp, float h)
            {
                float2 wd = normalize(_WindDirection.xz + 1e-4);
                float n1 = valueNoise(wp.xz * _WindScale     + _Time.y * _WindSpeed     * wd) * 2.0 - 1.0;
                float n2 = valueNoise(wp.xz * _WindGustScale + _Time.y * _WindGustSpeed * wd) * 2.0 - 1.0;
                float w  = n1 * _WindStrength + n2 * _WindGustStrength;
                float mask = h * h;
                float3 o = float3(wd.x, 0, wd.y) * w * mask;
                o.y = -abs(w) * mask * 0.15;
                return o;
            }

            float4 sampleInteraction(float3 worldPos, float bladeSeed)
            {
                float4 result = 0;
                float rs = lerp(0.85, 1.15, bladeSeed);
                float ss = lerp(0.85, 1.0,  frac(bladeSeed * 7.31));
                if (_GrassInteractionMode > 0.5 && _GrassInteractionMode < 1.5)
                {
                    float3 push = 0; float str = 0; int n = (int)_GrassInteractorCount;
                    for (int i = 0; i < n; i++)
                    {
                        float3 ip = _GrassInteractorPositions[i].xyz;
                        float  ir = max(_GrassInteractorPositions[i].w, 0.01) * rs;
                        float2 tv = worldPos.xz - ip.xz; float d = length(tv);
                        if (d >= ir) continue;
                        float t = d / ir;
                        float s = _GrassInteractorData[i].y
                                * max(1.0 - smoothstep(0.0, 0.3, t), pow(1.0 - t, 3.0))
                                * smoothstep(1.0, 1.0 - _InteractionRecoveryEdge, t) * ss;
                        push.xz += ((d > 0.05) ? normalize(tv) : float2(1, 0)) * s;
                        str = max(str, s);
                    }
                    result = float4(push.x, 0, push.z, str);
                }
                if (_GrassInteractionMode > 1.5)
                {
                    float2 uv = (worldPos.xz - _GrassInteractionParams.xy) * _GrassInteractionParams.z;
                    if (all(uv >= 0) && all(uv <= 1))
                    {
                        float4 rt = SAMPLE_TEXTURE2D_LOD(_GrassInteractionTex, sampler_GrassInteractionTex, uv, 0);
                        result = float4(rt.r, 0, rt.g, rt.b) * ss;
                    }
                }
                return result;
            }

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings shadowVert(Attributes IN)
            {
                Varyings OUT; ZERO_INITIALIZE(Varyings, OUT);
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_TRANSFER_INSTANCE_ID(IN, OUT);

                float  h         = saturate(IN.uv.y);
                float3 wp        = TransformObjectToWorld(IN.positionOS.xyz);
                float3 root      = float3(UNITY_MATRIX_M[0][3], UNITY_MATRIX_M[1][3], UNITY_MATRIX_M[2][3]);
                float  bladeSeed = frac(sin(dot(root.xz, float2(12.9898, 78.233))) * 43758.5453);

                float4 interaction  = sampleInteraction(wp, bladeSeed);
                float  interactMask = h * h;
                float  squash       = pow(saturate(interaction.w), _InteractionSquashPow);
                float  effSquash    = saturate(squash * lerp(0.92, 1.08, bladeSeed));

                float windSuppress = 1.0 - effSquash * _WindInteractionSuppress * interactMask;
                wp += computeWind(wp, h) * windSuppress;

                float3 push  = float3(interaction.x, 0, interaction.z) * _InteractionBendStrength * interactMask;
                push.y      -= sin(effSquash * 1.5707963) * _InteractionFlatten * interactMask * 2.0;
                push.xz     *= 1.0 + effSquash * interactMask * 0.35;
                wp          += push;

                OUT.positionCS = TransformWorldToHClip(wp);
                OUT.uv         = TRANSFORM_TEX(IN.uv, _BaseMap);
                return OUT;
            }

            void shadowFrag(Varyings IN)
            {
                UNITY_SETUP_INSTANCE_ID(IN);
                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, IN.uv);
                clip(tex.a - _Cutoff);
            }
            ENDHLSL
        }
    }
}
