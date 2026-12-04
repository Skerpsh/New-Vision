// Copyright (c) 2026 New Vision contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace PassthroughCameraSamples.MultiObjectDetection
{
    /// <summary>
    /// Turns the solid virtual hands (Meta's hand tracking building blocks) into a faint glowing outline in the theme's
    /// accent colour, like the Quest's own hands. OVRMeshRenderer puts its original material back every frame, so the
    /// shader of that material itself is swapped (the hand meshes appear a moment after tracking starts: checked twice a second).
    /// Per hand it also
    /// - dissolves the mesh in a long gradient towards the forearm, ending exactly where the mesh ends (measured once from
    ///   the skinned mesh), so there is no hard cut at the wrist,
    /// - fades the hand in and out with tracking confidence instead of popping it on and off.
    /// Finger joints are left raw: any smoothing adds lag, and a lagging outline over the real hand looks like bad tracking.
    /// </summary>
    public class HandOutline : MonoBehaviour
    {
        private static readonly int s_rimColor = Shader.PropertyToID("_RimColor");
        private static readonly int s_wristPos = Shader.PropertyToID("_WristPos");
        private static readonly int s_armDir = Shader.PropertyToID("_ArmDir");
        private static readonly int s_fade = Shader.PropertyToID("_Fade");
        private static readonly int s_fadeStart = Shader.PropertyToID("_FadeStart");
        private static readonly int s_fadeEnd = Shader.PropertyToID("_FadeEnd");

        // OVRMeshRenderer hides the hand outright on low confidence; we fade it ourselves instead
        private static readonly FieldInfo s_confidenceBehavior =
            typeof(OVRMeshRenderer).GetField("_confidenceBehavior", BindingFlags.Instance | BindingFlags.NonPublic);

        private const float FadeInPerSecond = 7f;
        private const float FadeOutPerSecond = 9f;
        private const float LowConfidenceAlpha = 0.3f;

        // The gradient: this long, ending a few mm before the end of the mesh, starting no further in than the palm heel
        private const float GradientLength = 0.11f;
        private const float EndInset = 0.002f;
        private const float EarliestStart = -0.065f;   // from the middle of the palm heel

        private class Hand
        {
            public OVRMeshRenderer Mesh;
            public SkinnedMeshRenderer Skin;
            public OVRSkeleton Skeleton;
            public MaterialPropertyBlock Block;
            public float Alpha;
            public bool Measured;
            public float FadeStart = -0.06f;   // until measured: a long gradient from mid-palm
            public float FadeEnd = 0.035f;
        }

        private Mesh m_bakeMesh;

        private Shader m_shader;
        private readonly HashSet<Material> m_materials = new();
        private readonly List<Hand> m_hands = new();
        private float m_nextSearch;

        private void Start()
        {
            m_shader = Resources.Load<Shader>("NewVision/HandRim");
            if (m_shader == null)
            {
                Debug.LogWarning("[NewVision] HandRim shader missing, hands keep their look");
                enabled = false;
                return;
            }
            NvStyle.EnsureTheme();
            NvStyle.ThemeChanged += Recolor;
        }

        private void OnDestroy() => NvStyle.ThemeChanged -= Recolor;

        private void Update()
        {
            if (Time.time < m_nextSearch)
            {
                return;
            }
            m_nextSearch = Time.time + 0.5f;
            foreach (var meshRenderer in FindObjectsByType<OVRMeshRenderer>(FindObjectsSortMode.None))
            {
                var skinned = meshRenderer.GetComponent<SkinnedMeshRenderer>();
                var material = skinned != null ? skinned.sharedMaterial : null;
                if (material == null || material.shader == m_shader)
                {
                    continue;
                }
                material.shader = m_shader;
                material.renderQueue = 3000;
                material.SetColor(s_rimColor, NvStyle.Accent);
                skinned.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                m_materials.Add(material);
                Track(meshRenderer, skinned);
                Debug.Log($"[NewVision] hand outline on {meshRenderer.name}");
            }
        }

        private void Track(OVRMeshRenderer meshRenderer, SkinnedMeshRenderer skinned)
        {
            foreach (var known in m_hands)
            {
                if (known.Mesh == meshRenderer)
                {
                    return;
                }
            }
            s_confidenceBehavior?.SetValue(meshRenderer, OVRMeshRenderer.ConfidenceBehavior.None);
            m_hands.Add(new Hand
            {
                Mesh = meshRenderer,
                Skin = skinned,
                Skeleton = meshRenderer.GetComponent<OVRSkeleton>(),
                Block = new MaterialPropertyBlock(),
            });
        }

        // After OVRSkeleton wrote this frame's raw joints (in its Update), before the hand is skinned and drawn
        private void LateUpdate()
        {
            var dt = Mathf.Max(1e-3f, Time.unscaledDeltaTime);
            for (var i = m_hands.Count - 1; i >= 0; i--)
            {
                var hand = m_hands[i];
                if (hand.Mesh == null || hand.Skin == null)
                {
                    m_hands.RemoveAt(i);
                    continue;
                }

                var valid = hand.Mesh.IsInitialized && hand.Mesh.IsDataValid;
                var target = !valid ? 0f : hand.Mesh.IsDataHighConfidence ? 1f : LowConfidenceAlpha;
                hand.Alpha = Mathf.MoveTowards(hand.Alpha, target, dt * (target > hand.Alpha ? FadeInPerSecond : FadeOutPerSecond));
                var visible = hand.Alpha > 0.005f && hand.Mesh.IsInitialized;
                if (hand.Skin.enabled != visible)
                {
                    hand.Skin.enabled = visible;
                }
                if (!visible)
                {
                    continue;
                }
                Apply(hand);
            }
        }

        private void Apply(Hand hand)
        {
            var wrist = Vector3.zero;
            var arm = Vector3.zero;
            if (hand.Skeleton != null && hand.Skeleton.IsInitialized && hand.Skeleton.Bones != null)
            {
                Transform wristBone = null;
                Transform middleBone = null;
                foreach (var bone in hand.Skeleton.Bones)
                {
                    if (bone.Id == OVRSkeleton.BoneId.XRHand_Wrist)
                    {
                        wristBone = bone.Transform;
                    }
                    else if (bone.Id == OVRSkeleton.BoneId.XRHand_MiddleProximal)
                    {
                        middleBone = bone.Transform;
                    }
                }
                if (wristBone != null && middleBone != null)
                {
                    wrist = wristBone.position;
                    var toFingers = middleBone.position - wrist;
                    arm = toFingers.sqrMagnitude > 1e-6f ? -toFingers.normalized : Vector3.zero;
                }
            }
            if (!hand.Measured && arm != Vector3.zero && hand.Mesh.IsDataHighConfidence)
            {
                Measure(hand, wrist, arm);
            }

            hand.Skin.GetPropertyBlock(hand.Block);
            hand.Block.SetVector(s_wristPos, wrist);
            // No skeleton (old hand skeleton): zero direction = no forearm fade, just the confidence fade
            hand.Block.SetVector(s_armDir, arm);
            hand.Block.SetFloat(s_fade, hand.Alpha);
            hand.Block.SetFloat(s_fadeStart, hand.FadeStart);
            hand.Block.SetFloat(s_fadeEnd, hand.FadeEnd);
            hand.Skin.SetPropertyBlock(hand.Block);
        }

        /// <summary>
        /// How far the hand mesh reaches past the wrist towards the elbow (its forearm stub differs between runtimes):
        /// the gradient has to reach zero exactly there, or the end of the mesh still shows as an edge.
        /// </summary>
        private void Measure(Hand hand, Vector3 wrist, Vector3 arm)
        {
            m_bakeMesh ??= new Mesh();
            hand.Skin.BakeMesh(m_bakeMesh, true);
            var vertices = m_bakeMesh.vertices;
            if (vertices.Length == 0)
            {
                return;
            }
            var t = hand.Skin.transform;
            var position = t.position;
            var rotation = t.rotation;
            var far = float.MinValue;
            var near = float.MaxValue;
            foreach (var v in vertices)
            {
                var along = Vector3.Dot(position + rotation * v - wrist, arm);
                far = Mathf.Max(far, along);
                near = Mathf.Min(near, along);
            }
            hand.FadeEnd = Mathf.Max(0.005f, far - EndInset);
            hand.FadeStart = Mathf.Max(EarliestStart, hand.FadeEnd - GradientLength);
            hand.Measured = true;
            Debug.Log($"[NewVision] hand outline {hand.Mesh.name}: mesh reaches {far * 100f:F1} cm towards the elbow, " +
                      $"{-near * 100f:F1} cm to the fingertips; fade {hand.FadeStart * 100f:F1}..{hand.FadeEnd * 100f:F1} cm");
        }

        private void Recolor()
        {
            foreach (var material in m_materials)
            {
                if (material != null)
                {
                    material.SetColor(s_rimColor, NvStyle.Accent);
                }
            }
        }
    }
}
