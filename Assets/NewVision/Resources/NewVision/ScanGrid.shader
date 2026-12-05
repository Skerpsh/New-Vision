// Copyright (c) 2026 New Vision contributors
// SPDX-License-Identifier: AGPL-3.0-only
// Scan vision: the real room drawn over with a cubic grid, from the headset's depth map (Depth API).
// Drawn on the inside of a big sphere around the head, so every pixel of the view runs once: the pixel is projected
// into the depth map, the depth there is turned back into the world point of the real surface, and grid lines are
// drawn where that point crosses a cell boundary. Lines along the surface's own normal are left out, so a wall shows
// a square grid instead of flashing solid. A wave from the head reveals the grid (_RevealRadius) and a ring of light
// runs outward on top (_PingRadius). The cold tint is drawn here too; the passthrough's own colour is greyed out by
// ScanVision through the passthrough layer. Single-pass instanced stereo, premultiplied alpha.
Shader "NewVision/ScanGrid"
{
    Properties
    {
        _GridColor ("Grid colour", Color) = (0.5, 0.8, 1, 0.38)
        _NodeColor ("Node colour", Color) = (0.85, 0.95, 1, 1)
        _Tint ("Tint (alpha = strength)", Color) = (0.02, 0.07, 0.2, 0.3)
        _Cell ("Cell size, m", Float) = 0.5
        _LineWidth ("Line width, m", Float) = 0.0025
        _FadeNear ("Grid fade start, m", Float) = 3.5
        _FadeFar ("Grid fade end, m", Float) = 6.5
        _RevealRadius ("Reveal radius, m", Float) = 0
        _PingRadius ("Ping ring radius, m", Float) = 0
        _PingWidth ("Ping ring width, m", Float) = 0.25
        _PingGlow ("Ping ring strength", Float) = 0
        _Strength ("Overall strength", Float) = 1
        _DepthReady ("Depth map available", Float) = 0
        _SurfaceLines ("Grid on surfaces (0 = only the tint)", Float) = 1
    }

    SubShader
    {
        // Over the passthrough and the room, under the HUD canvases (they sit at Transparent)
        Tags { "Queue"="Transparent-20" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Front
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
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // Set globally by Meta's EnvironmentDepthManager (one slice / matrix per eye)
            UNITY_DECLARE_TEX2DARRAY(_EnvironmentDepthTexture);
            float4x4 _EnvironmentDepthReprojectionMatrices[2];
            // Their inverses, set by ScanVision right before rendering
            float4x4 _NvDepthInverseReprojection[2];
            // One texel of the depth map (1 / width, 1 / height), set by ScanVision
            float4 _NvDepthTexel;

            fixed4 _GridColor;
            fixed4 _NodeColor;
            fixed4 _Tint;
            float _Cell;
            float _LineWidth;
            float _FadeNear;
            float _FadeFar;
            float4 _ScanOrigin;
            float _RevealRadius;
            float _PingRadius;
            float _PingWidth;
            float _PingGlow;
            float _Strength;
            float _DepthReady;
            float _SurfaceLines;

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                return o;
            }

            // 1 inside the revealed sphere, soft edge
            float Revealed(float r)
            {
                return saturate((_RevealRadius - r) / 0.35);
            }

            // World point of the real surface at one spot of the depth map
            float3 SurfacePoint(float2 uv, int eye)
            {
                float depth = UNITY_SAMPLE_TEX2DARRAY_LOD(_EnvironmentDepthTexture, float3(saturate(uv), eye), 0).r;
                depth = clamp(depth, 1e-5, 0.9999);
                float4 world = mul(_NvDepthInverseReprojection[eye], float4(float3(saturate(uv), depth) * 2.0 - 1.0, 1.0));
                return world.xyz / world.w;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                int eye = unity_StereoEyeIndex;

                // No early returns: ddx / ddy below need every pixel of the 2x2 quad to run the same code
                float4 hcs = mul(_EnvironmentDepthReprojectionMatrices[eye], float4(i.worldPos, 1.0));
                float2 uv = hcs.xy / max(hcs.w, 1e-5) * 0.5 + 0.5;
                float valid = _DepthReady * step(1e-5, hcs.w) * step(0.0, min(uv.x, uv.y)) * step(max(uv.x, uv.y), 1.0);
                float depth = UNITY_SAMPLE_TEX2DARRAY_LOD(_EnvironmentDepthTexture, float3(saturate(uv), eye), 0).r;
                valid *= step(1e-5, depth) * step(depth, 0.9999);
                depth = clamp(depth, 1e-5, 0.9999);

                // World point of the real surface seen through this pixel. The depth map is far coarser than the
                // view, so on its own the grid would follow its texel steps (stair steps, crawling lines): the point is
                // averaged with four neighbours a texel away, each only if it lies on the same surface (edge-aware).
                float4 world = mul(_NvDepthInverseReprojection[eye], float4(float3(saturate(uv), depth) * 2.0 - 1.0, 1.0));
                float3 p0 = world.xyz / world.w;
                float dist0 = length(p0 - _WorldSpaceCameraPos);
                float2 t = _NvDepthTexel.xy * 1.25;
                float3 sum = p0 * 2.0;
                float weight = 2.0;
                float3 q;
                float w;
                q = SurfacePoint(uv + float2(t.x, 0), eye);  w = step(length(q - p0), 0.04 * dist0 + 0.02); sum += q * w; weight += w;
                q = SurfacePoint(uv - float2(t.x, 0), eye);  w = step(length(q - p0), 0.04 * dist0 + 0.02); sum += q * w; weight += w;
                q = SurfacePoint(uv + float2(0, t.y), eye);  w = step(length(q - p0), 0.04 * dist0 + 0.02); sum += q * w; weight += w;
                q = SurfacePoint(uv - float2(0, t.y), eye);  w = step(length(q - p0), 0.04 * dist0 + 0.02); sum += q * w; weight += w;
                float3 p = sum / weight;
                float dist = length(p - _WorldSpaceCameraPos);

                // Surface normal from the neighbouring pixels; edges between near and far things are faded out
                float3 dx = ddx(p);
                float3 dy = ddy(p);
                float3 n = normalize(cross(dy, dx) + 1e-6);
                float footprint = length(fwidth(p));
                float edge = 1.0 - smoothstep(0.03 * dist, 0.09 * dist, footprint);

                // Distance (m) to the nearest cell plane on each axis, anti-aliased by the pixel's size in the world
                float3 g = abs(frac(p / _Cell + 0.5) - 0.5) * _Cell;
                // A line thinner than a pixel is drawn one pixel wide and fainter instead, so it doesn't break up
                float3 aa = max(fwidth(p), 1e-5);
                float3 halfWidth = max(_LineWidth * 0.5, aa * 0.5);
                float3 coverage = saturate(_LineWidth / (2.0 * halfWidth));
                float3 lines = (1.0 - smoothstep(halfWidth - aa * 0.5, halfWidth + aa * 0.5, g)) * coverage;
                // Planes facing the same way as the surface would light it up whole: leave them out
                float3 axisWeight = saturate((1.0 - abs(n)) * 4.0);
                lines *= axisWeight;
                float grid = max(max(lines.x, lines.y), lines.z);
                // Where two lines cross: a brighter node
                float node = max(max(lines.x * lines.y, lines.y * lines.z), lines.x * lines.z);

                // Without depth (no map yet, outside the depth camera, too far) only the tint, once the wave is past 4 m
                float r = lerp(4.0, length(p - _ScanOrigin.xyz), valid);
                float inside = Revealed(r);
                edge *= valid;
                float fade = 1.0 - smoothstep(_FadeNear, _FadeFar, dist);

                float gridAlpha = saturate(grid * _GridColor.a + node * 0.25) * fade * edge * inside * _SurfaceLines;

                // Ping ring: a band of light on the real surfaces, moving outward from where the scan started
                float ringT = (r - _PingRadius) / max(_PingWidth, 1e-3);
                float ring = exp(-ringT * ringT) * _PingGlow * edge;
                // Trailing glow behind the front, brightest on the grid lines
                float trail = saturate(1.0 - (_PingRadius - r) / 1.2) * step(r, _PingRadius) * _PingGlow * 0.6;

                float tintAlpha = _Tint.a * inside;
                float3 color = _Tint.rgb * tintAlpha;
                float alpha = tintAlpha;

                float3 lineColor = lerp(_GridColor.rgb, _NodeColor.rgb, saturate(node * 1.5 + trail));
                float lineAlpha = saturate(gridAlpha * (1.0 + trail));
                color = color * (1.0 - lineAlpha) + lineColor * lineAlpha;
                alpha = alpha * (1.0 - lineAlpha) + lineAlpha;

                // The ring adds light (premultiplied: colour without matching alpha brightens the passthrough)
                color += _NodeColor.rgb * ring * 0.8;
                alpha = saturate(alpha + ring * 0.25);

                return fixed4(color, alpha) * _Strength;
            }
            ENDCG
        }
    }
}
