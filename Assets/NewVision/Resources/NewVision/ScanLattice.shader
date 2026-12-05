// Copyright (c) 2026 New Vision contributors
// SPDX-License-Identifier: AGPL-3.0-only
// Scan vision, the grid in the air: a 3D lattice of thin lines around the head (built by ScanVision as one segment per
// cell edge), so the room reads as if it were filled with a wireframe cube. Each segment is a quad widened in the
// vertex shader to a fixed width in pixels, so lines stay crisp and the same thickness at any distance (no stair
// steps, no shimmer from sub-pixel lines: a line thinner than a pixel is drawn one pixel wide and fainter).
// Lines stop at real surfaces using the headset's depth map, fade out with distance from the head and in very close
// to the eyes, appear with the reveal wave and light up with the ping ring. Single-pass instanced, premultiplied alpha.
Shader "NewVision/ScanLattice"
{
    Properties
    {
        _GridColor ("Line colour", Color) = (0.55, 0.82, 1, 0.22)
        _NodeColor ("Ring colour", Color) = (0.85, 0.95, 1, 1)
        _WidthPx ("Line width, px", Float) = 1.1
        _FadeNear ("Fade start, m", Float) = 2.5
        _FadeFar ("Fade end, m", Float) = 4.5
        _NearHide ("Hidden closer than, m", Float) = 0.25
        _RevealRadius ("Reveal radius, m", Float) = 0
        _PingRadius ("Ping ring radius, m", Float) = 0
        _PingWidth ("Ping ring width, m", Float) = 0.25
        _PingGlow ("Ping ring strength", Float) = 0
        _Strength ("Overall strength", Float) = 1
        _DepthReady ("Depth map available", Float) = 0
    }

    SubShader
    {
        // Right after the surface grid (Transparent-20), still under the HUD canvases
        Tags { "Queue"="Transparent-19" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off
        ZWrite Off
        ZTest LEqual
        Blend One OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;    // this end of the segment (object space)
                float3 other : NORMAL;       // the other end of the segment (object space)
                float2 side : TEXCOORD0;     // x: -1 / +1 across the line, y: 0 at the start, 1 at the end
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                float across : TEXCOORD1;    // -1..1 across the drawn quad
                float coverage : TEXCOORD2;  // < 1 when the wanted line is thinner than what is drawn
                UNITY_VERTEX_OUTPUT_STEREO
            };

            UNITY_DECLARE_TEX2DARRAY(_EnvironmentDepthTexture);
            float4x4 _EnvironmentDepthReprojectionMatrices[2];
            float4x4 _NvDepthInverseReprojection[2];

            fixed4 _GridColor;
            fixed4 _NodeColor;
            float _WidthPx;
            float _FadeNear;
            float _FadeFar;
            float _NearHide;
            float4 _ScanOrigin;
            float _RevealRadius;
            float _PingRadius;
            float _PingWidth;
            float _PingGlow;
            float _Strength;
            float _DepthReady;

            // Moves a view-space point that is behind the near plane along the segment until it is just in front
            float3 ClipToNear(float3 a, float3 b)
            {
                const float nearZ = -0.05;   // view space looks down -z
                if (a.z > nearZ && b.z < nearZ)
                {
                    a = lerp(a, b, (a.z - nearZ) / (a.z - b.z));
                }
                return a;
            }

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float3 worldA = mul(unity_ObjectToWorld, v.vertex).xyz;
                float3 worldB = mul(unity_ObjectToWorld, float4(v.other, 1.0)).xyz;
                float3 viewA = mul(UNITY_MATRIX_V, float4(worldA, 1.0)).xyz;
                float3 viewB = mul(UNITY_MATRIX_V, float4(worldB, 1.0)).xyz;
                viewA = ClipToNear(viewA, viewB);
                viewB = ClipToNear(viewB, viewA);

                float4 clipA = mul(UNITY_MATRIX_P, float4(viewA, 1.0));
                float4 clipB = mul(UNITY_MATRIX_P, float4(viewB, 1.0));
                float2 screenA = clipA.xy / max(abs(clipA.w), 1e-5) * _ScreenParams.xy;
                float2 screenB = clipB.xy / max(abs(clipB.w), 1e-5) * _ScreenParams.xy;
                float2 dir = screenB - screenA;
                dir = dot(dir, dir) > 1e-8 ? normalize(dir) : float2(1.0, 0.0);
                // Both ends widen to the same side: the far end measures its direction backwards, so flip it
                dir *= v.side.y > 0.5 ? -1.0 : 1.0;
                float2 normal = float2(-dir.y, dir.x);

                // Drawn at least ~1.6 px wide (room for the anti-aliased edge); thinner lines are faded instead
                float drawPx = max(_WidthPx, 1.0) + 1.2;
                float2 offset = normal * v.side.x * drawPx / _ScreenParams.xy;   // half of drawPx * 2 (NDC spans 2)
                clipA.xy += offset * clipA.w;

                o.pos = clipA;
                o.worldPos = worldA;   // only differs from the clipped point right at the eye, where the line is faded out anyway
                o.across = v.side.x;
                o.coverage = saturate(_WidthPx);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                int eye = unity_StereoEyeIndex;

                // Anti-aliased line profile across the quad
                float drawPx = max(_WidthPx, 1.0) + 1.2;
                float px = abs(i.across) * drawPx * 0.5;          // pixels from the centre of the line
                float halfLine = max(_WidthPx, 1.0) * 0.5;
                float profile = 1.0 - smoothstep(halfLine - 0.5, halfLine + 0.5, px);
                profile *= i.coverage;

                float dist = length(i.worldPos - _WorldSpaceCameraPos);
                float fade = (1.0 - smoothstep(_FadeNear, _FadeFar, dist)) * smoothstep(_NearHide, _NearHide + 0.35, dist);

                // Behind a real surface: hidden (softly, the depth map is coarse and a little noisy)
                float4 hcs = mul(_EnvironmentDepthReprojectionMatrices[eye], float4(i.worldPos, 1.0));
                float2 uv = hcs.xy / max(hcs.w, 1e-5) * 0.5 + 0.5;
                float valid = _DepthReady * step(1e-5, hcs.w) * step(0.0, min(uv.x, uv.y)) * step(max(uv.x, uv.y), 1.0);
                float depth = UNITY_SAMPLE_TEX2DARRAY_LOD(_EnvironmentDepthTexture, float3(saturate(uv), eye), 0).r;
                valid *= step(1e-5, depth) * step(depth, 0.9999);
                float4 world = mul(_NvDepthInverseReprojection[eye], float4(float3(saturate(uv), clamp(depth, 1e-5, 0.9999)) * 2.0 - 1.0, 1.0));
                float surfaceDist = length(world.xyz / world.w - _WorldSpaceCameraPos);
                float bias = 0.04 + 0.02 * surfaceDist;
                float visible = lerp(1.0, 1.0 - smoothstep(surfaceDist - bias, surfaceDist + bias, dist), valid);

                // Reveal wave and ping ring, measured from where the scan started
                float r = length(i.worldPos - _ScanOrigin.xyz);
                float inside = saturate((_RevealRadius - r) / 0.35);
                float ringT = (r - _PingRadius) / max(_PingWidth, 1e-3);
                float ring = exp(-ringT * ringT) * _PingGlow;

                float a = profile * fade * visible * inside * saturate(_GridColor.a + ring * 0.6);
                float3 color = lerp(_GridColor.rgb, _NodeColor.rgb, saturate(ring)) * a;
                return fixed4(color, a) * _Strength;
            }
            ENDCG
        }
    }
}
