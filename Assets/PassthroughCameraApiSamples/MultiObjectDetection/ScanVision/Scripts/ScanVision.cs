// Copyright (c) 2026 New Vision contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Generic;
using Meta.XR.EnvironmentDepth;
using UnityEngine;
using UnityEngine.UI;

namespace PassthroughCameraSamples.MultiObjectDetection
{
    /// <summary>
    /// Scan vision (wrist panel VISION > SIGHT > SCAN): the room seen like a machine sees it. A cubic grid lies on every
    /// real surface (from the headset's depth map, shader NewVision/ScanGrid), the passthrough turns grey and cold blue,
    /// and every object the detector sees gets a marker with its distance; things seen earlier (ObjectMemory) get a dim
    /// marker with how long ago. Turning it on sends a wave from the head that reveals the grid; PING sends another
    /// ring of light; turning it off pulls the grid back in. The stick shows "SCAN ON" / "SCAN OFF" (no beep).
    /// </summary>
    public class ScanVision : MonoBehaviour
    {
        private const string EnabledKey = "NewVision.ScanVision";
        private const string CellKey = "NewVision.ScanCell";

        private const float SphereRadius = 8f;          // the grid sphere around the head (inside the camera's far plane)
        private const float RevealSpeed = 4.5f;         // m/s, the wave that reveals the grid
        private const float HideSpeed = 9f;             // m/s, the grid pulled back in
        private const float RevealMax = 14f;
        private const float PingSpeed = 4.5f;
        private const float PingRange = 7f;
        private const float GreySeconds = 0.8f;         // passthrough fading to grey and back

        // Passthrough colour while scanning: almost no colour, a little darker, a little more contrast
        private const float PassthroughSaturation = -0.85f;
        private const float PassthroughBrightness = -0.08f;
        private const float PassthroughContrast = 0.12f;

        private const int MaxLiveMarkers = 8;
        private const int MaxMemoryMarkers = 6;
        private const float MemoryMarkerRange = 8f;
        private const float MarkerUnits = 100f;
        private const float MarkerAngleDeg = 2.2f;

        public static readonly float[] CellSizes = { 0.25f, 0.5f, 1f };
        public static readonly string[] CellNames = { "25CM", "50CM", "1M" };

        private static readonly int s_reprojectionId = Shader.PropertyToID("_EnvironmentDepthReprojectionMatrices");
        private static readonly int s_inverseId = Shader.PropertyToID("_NvDepthInverseReprojection");
        private static readonly int s_cellId = Shader.PropertyToID("_Cell");
        private static readonly int s_originId = Shader.PropertyToID("_ScanOrigin");
        private static readonly int s_revealId = Shader.PropertyToID("_RevealRadius");
        private static readonly int s_pingId = Shader.PropertyToID("_PingRadius");
        private static readonly int s_pingGlowId = Shader.PropertyToID("_PingGlow");
        private static readonly int s_depthReadyId = Shader.PropertyToID("_DepthReady");
        private static readonly int s_depthTextureId = Shader.PropertyToID("_EnvironmentDepthTexture");
        private static readonly int s_depthTexelId = Shader.PropertyToID("_NvDepthTexel");
        private static readonly int s_fadeNearId = Shader.PropertyToID("_FadeNear");
        private static readonly int s_fadeFarId = Shader.PropertyToID("_FadeFar");

        // The grid in the air: lattice nodes per axis around the head (odd, so the head sits in the middle cell)
        private const int LatticeMaxNodes = 25;
        private const float LatticeRange = 4.5f;   // m, how far the air grid reaches (also capped by the node count)

        private readonly List<Matrix4x4> m_reprojection = new();
        private readonly Matrix4x4[] m_inverse = { Matrix4x4.identity, Matrix4x4.identity };

        private SentisInferenceUiManager m_ui;
        private ObjectMemory m_memory;
        private Transform m_head;
        private StickClient m_stick;

        private EnvironmentDepthManager m_depth;
        private bool m_depthWasEnabled;
        private bool m_depthCreatedHere;

        private Transform m_sphere;
        private Material m_material;
        private Transform m_lattice;
        private Material m_latticeMaterial;
        private Mesh m_latticeMesh;
        private float m_latticeCell;
        private OVRPassthroughLayer[] m_passthrough;

        private bool m_enabled;
        private int m_cellIndex = 1;
        private float m_reveal;          // m, 0 = hidden
        private float m_ping = -1f;      // m, < 0 = no ring
        private float m_grey;            // 0..1 passthrough greyed out
        private bool m_greyApplied;
        private Vector3 m_origin;

        private readonly List<Marker> m_markers = new();
        private Transform m_markerRoot;

        /// <summary>The depth map isn't supported here (Quest 2 and older, or the Depth API is off).</summary>
        public bool Supported => EnvironmentDepthManager.IsSupported;

        /// <summary>The depth map is running (the grid can be drawn).</summary>
        public bool DepthReady => m_depth != null && m_depth.isActiveAndEnabled && m_depth.IsDepthAvailable;

        public bool Enabled
        {
            get => m_enabled;
            set
            {
                if (m_enabled == value)
                {
                    return;
                }
                m_enabled = value;
                PlayerPrefs.SetInt(EnabledKey, value ? 1 : 0);
                PlayerPrefs.Save();
                if (value)
                {
                    StartScan();
                }
                Debug.Log($"[NewVision] scan vision {(value ? "on" : "off")}");
                if (m_stick != null && m_stick.Connected)
                {
                    _ = m_stick.Send(value ? "LOG SCAN ON" : "LOG SCAN OFF");
                }
            }
        }

        /// <summary>Grid cell size (wrist panel > GRID), saved.</summary>
        public int CellIndex
        {
            get => m_cellIndex;
            set
            {
                m_cellIndex = ((value % CellSizes.Length) + CellSizes.Length) % CellSizes.Length;
                PlayerPrefs.SetInt(CellKey, m_cellIndex);
                PlayerPrefs.Save();
                if (m_material != null)
                {
                    m_material.SetFloat(s_cellId, CellSizes[m_cellIndex]);
                }
                BuildLattice();
            }
        }

        public void Init(SentisInferenceUiManager ui, ObjectMemory memory, Transform head, StickClient stick)
        {
            m_ui = ui;
            m_memory = memory;
            m_head = head;
            m_stick = stick;
            NvStyle.EnsureTheme();
            m_cellIndex = Mathf.Clamp(PlayerPrefs.GetInt(CellKey, m_cellIndex), 0, CellSizes.Length - 1);

            var shader = Resources.Load<Shader>("NewVision/ScanGrid");
            if (shader == null)
            {
                Debug.LogError("[NewVision] scan vision: shader NewVision/ScanGrid not found");
                enabled = false;
                return;
            }
            m_material = new Material(shader);
            m_material.SetFloat(s_cellId, CellSizes[m_cellIndex]);

            // A sphere around the head, drawn from the inside: every pixel of the view runs the grid shader once
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = "ScanGrid";
            Destroy(sphere.GetComponent<Collider>());
            sphere.transform.SetParent(transform, false);
            sphere.transform.localScale = Vector3.one * (SphereRadius * 2f);
            var meshRenderer = sphere.GetComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = m_material;
            meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            m_sphere = sphere.transform;
            m_sphere.gameObject.SetActive(false);

            // The same grid continued through the air, as real line geometry (shader NewVision/ScanLattice)
            var latticeShader = Resources.Load<Shader>("NewVision/ScanLattice");
            if (latticeShader != null)
            {
                m_latticeMaterial = new Material(latticeShader);
                var lattice = new GameObject("ScanLattice");
                lattice.transform.SetParent(transform, false);
                lattice.AddComponent<MeshFilter>();
                var latticeRenderer = lattice.AddComponent<MeshRenderer>();
                latticeRenderer.sharedMaterial = m_latticeMaterial;
                latticeRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                latticeRenderer.receiveShadows = false;
                m_lattice = lattice.transform;
                m_lattice.gameObject.SetActive(false);
                BuildLattice();
            }
            else
            {
                Debug.LogError("[NewVision] scan vision: shader NewVision/ScanLattice not found");
            }

            m_markerRoot = new GameObject("ScanMarkers").transform;
            m_markerRoot.SetParent(transform, false);

            Camera.onPreRender += OnCameraPreRender;

            if (PlayerPrefs.GetInt(EnabledKey, 0) == 1)
            {
                Enabled = true;
            }
        }

        private void OnDestroy()
        {
            Camera.onPreRender -= OnCameraPreRender;
            SetPassthroughGrey(0f);
            if (m_material != null)
            {
                Destroy(m_material);
            }
            if (m_latticeMaterial != null)
            {
                Destroy(m_latticeMaterial);
            }
            if (m_latticeMesh != null)
            {
                Destroy(m_latticeMesh);
            }
        }

        /// <summary>
        /// The air grid: every cell edge of a cube of lattice nodes around the head is one segment, drawn as a quad
        /// that the shader widens to a fixed pixel width. The mesh is built once per cell size and only moved, snapped
        /// to whole cells, so the lines stay fixed in the room while the head moves.
        /// </summary>
        private void BuildLattice()
        {
            if (m_lattice == null)
            {
                return;
            }
            var cell = CellSizes[m_cellIndex];
            if (m_latticeMesh != null && Mathf.Approximately(cell, m_latticeCell))
            {
                return;
            }
            m_latticeCell = cell;
            var half = Mathf.Min((LatticeMaxNodes - 1) / 2, Mathf.CeilToInt(LatticeRange / cell));
            var nodes = half * 2 + 1;
            var segments = 3 * nodes * nodes * (nodes - 1);
            var vertices = new Vector3[segments * 4];
            var others = new Vector3[segments * 4];
            var sides = new Vector2[segments * 4];
            var indices = new int[segments * 6];
            var v = 0;
            var k = 0;
            for (var axis = 0; axis < 3; axis++)
            {
                for (var a = -half; a <= half; a++)
                {
                    for (var b = -half; b <= half; b++)
                    {
                        for (var c = -half; c < half; c++)
                        {
                            var start = LatticePoint(axis, a, b, c) * cell;
                            var end = LatticePoint(axis, a, b, c + 1) * cell;
                            vertices[v] = start; others[v] = end; sides[v] = new Vector2(-1f, 0f);
                            vertices[v + 1] = start; others[v + 1] = end; sides[v + 1] = new Vector2(1f, 0f);
                            vertices[v + 2] = end; others[v + 2] = start; sides[v + 2] = new Vector2(-1f, 1f);
                            vertices[v + 3] = end; others[v + 3] = start; sides[v + 3] = new Vector2(1f, 1f);
                            indices[k] = v; indices[k + 1] = v + 1; indices[k + 2] = v + 2;
                            indices[k + 3] = v + 1; indices[k + 4] = v + 3; indices[k + 5] = v + 2;
                            v += 4;
                            k += 6;
                        }
                    }
                }
            }
            if (m_latticeMesh == null)
            {
                m_latticeMesh = new Mesh { name = "ScanLattice" };
            }
            m_latticeMesh.Clear();
            m_latticeMesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            m_latticeMesh.vertices = vertices;
            m_latticeMesh.normals = others;
            m_latticeMesh.uv = sides;
            m_latticeMesh.SetIndices(indices, MeshTopology.Triangles, 0, false);
            var extent = half * cell + 1f;
            m_latticeMesh.bounds = new Bounds(Vector3.zero, Vector3.one * extent * 2f);
            m_lattice.GetComponent<MeshFilter>().sharedMesh = m_latticeMesh;

            var reach = half * cell;
            m_latticeMaterial.SetFloat(s_fadeNearId, reach * 0.55f);
            m_latticeMaterial.SetFloat(s_fadeFarId, reach * 0.95f);
            Debug.Log($"[NewVision] scan vision: air grid {nodes}^3 nodes, {segments} lines, cell {cell} m, reach {reach:0.0} m");
        }

        private static Vector3 LatticePoint(int axis, int a, int b, int c)
        {
            return axis switch
            {
                0 => new Vector3(c, a, b),
                1 => new Vector3(a, c, b),
                _ => new Vector3(a, b, c)
            };
        }

        /// <summary>Another ring of light from the head (wrist panel > PING).</summary>
        public void Ping()
        {
            if (!m_enabled || m_head == null)
            {
                return;
            }
            m_origin = m_head.position;
            m_ping = 0f;
        }

        private void StartScan()
        {
            EnsureDepth();
            if (m_head != null)
            {
                m_origin = m_head.position;
            }
            m_reveal = Mathf.Min(m_reveal, 0.01f);
            m_ping = 0f;
        }

        /// <summary>
        /// The depth map comes from Meta's EnvironmentDepthManager. Object distances already use one through
        /// EnvironmentRaycastManager; if there is none, one is made here and switched off again with the scan.
        /// </summary>
        private void EnsureDepth()
        {
            if (m_depth == null)
            {
                m_depth = FindAnyObjectByType<EnvironmentDepthManager>(FindObjectsInactive.Include);
                if (m_depth == null)
                {
                    if (!EnvironmentDepthManager.IsSupported)
                    {
                        Debug.LogWarning("[NewVision] scan vision: the depth map is not supported on this device");
                        return;
                    }
                    var go = new GameObject("ScanDepth");
                    go.transform.SetParent(transform, false);
                    go.SetActive(false);
                    m_depth = go.AddComponent<EnvironmentDepthManager>();
                    m_depth.OcclusionShadersMode = OcclusionShadersMode.None;   // only the raw map is needed
                    go.SetActive(true);
                    m_depthCreatedHere = true;
                    Debug.Log("[NewVision] scan vision: started a depth manager");
                }
                m_depthWasEnabled = m_depth.enabled && m_depth.gameObject.activeInHierarchy;
            }
            if (!m_depth.gameObject.activeSelf)
            {
                m_depth.gameObject.SetActive(true);
            }
            m_depth.enabled = true;
        }

        private void ReleaseDepth()
        {
            // Never switch off a depth manager that something else had running
            if (m_depth == null || (m_depthWasEnabled && !m_depthCreatedHere))
            {
                return;
            }
            m_depth.enabled = false;
        }

        private void Update()
        {
            if (m_material == null || m_head == null)
            {
                return;
            }
            var dt = Time.deltaTime;

            // Wave out when on, back in when off
            if (m_enabled)
            {
                m_reveal = Mathf.Min(RevealMax, m_reveal + RevealSpeed * dt * (0.4f + 0.6f * Mathf.Clamp01(m_reveal / 1.5f + 0.2f)));
            }
            else if (m_reveal > 0f)
            {
                m_reveal = Mathf.Max(0f, m_reveal - HideSpeed * dt);
                if (m_reveal <= 0f)
                {
                    ReleaseDepth();
                }
            }
            if (m_ping >= 0f)
            {
                m_ping += PingSpeed * dt;
                if (m_ping > PingRange)
                {
                    m_ping = -1f;
                }
            }
            m_grey = Mathf.MoveTowards(m_grey, m_enabled ? 1f : 0f, dt / GreySeconds);
            SetPassthroughGrey(m_grey);

            var visible = m_reveal > 0f;
            if (m_sphere.gameObject.activeSelf != visible)
            {
                m_sphere.gameObject.SetActive(visible);
            }
            if (visible)
            {
                m_sphere.position = m_head.position;
                m_material.SetVector(s_originId, m_origin);
                m_material.SetFloat(s_revealId, m_reveal);
                m_material.SetFloat(s_pingId, Mathf.Max(0f, m_ping));
                // The ring fades as it travels
                m_material.SetFloat(s_pingGlowId, m_ping < 0f ? 0f : 1f - Mathf.Clamp01(m_ping / PingRange));
                m_material.SetFloat(s_depthReadyId, DepthReady ? 1f : 0f);
            }
            if (m_lattice != null)
            {
                if (m_lattice.gameObject.activeSelf != visible)
                {
                    m_lattice.gameObject.SetActive(visible);
                }
                if (visible)
                {
                    PlaceLattice();
                    m_latticeMaterial.SetVector(s_originId, m_origin);
                    m_latticeMaterial.SetFloat(s_revealId, m_reveal);
                    m_latticeMaterial.SetFloat(s_pingId, Mathf.Max(0f, m_ping));
                    m_latticeMaterial.SetFloat(s_pingGlowId, m_ping < 0f ? 0f : 1f - Mathf.Clamp01(m_ping / PingRange));
                    m_latticeMaterial.SetFloat(s_depthReadyId, DepthReady ? 1f : 0f);
                }
            }

            UpdateMarkers(m_enabled && m_reveal > 1f);
        }

        /// <summary>
        /// The shader turns depth-map pixels back into world points with the inverse of the depth reprojection.
        /// Computed right before each render, from the same matrices the shader gets, so the grid doesn't swim.
        /// </summary>
        private void OnCameraPreRender(Camera cam)
        {
            if (m_material == null || m_sphere == null || !m_sphere.gameObject.activeSelf)
            {
                return;
            }
            if (m_head != null)
            {
                m_sphere.position = m_head.position;
            }
            PlaceLattice();
            var depthTexture = Shader.GetGlobalTexture(s_depthTextureId);
            if (depthTexture != null && depthTexture.width > 0)
            {
                m_material.SetVector(s_depthTexelId, new Vector4(1f / depthTexture.width, 1f / depthTexture.height, 0f, 0f));
            }
            m_reprojection.Clear();
            Shader.GetGlobalMatrixArray(s_reprojectionId, m_reprojection);
            if (m_reprojection.Count < 2)
            {
                m_material.SetFloat(s_depthReadyId, 0f);
                return;
            }
            for (var i = 0; i < 2; i++)
            {
                m_inverse[i] = m_reprojection[i].inverse;
            }
            Shader.SetGlobalMatrixArray(s_inverseId, m_inverse);
        }

        /// <summary>The air grid follows the head in whole cells, so its lines never move relative to the room.</summary>
        private void PlaceLattice()
        {
            if (m_lattice == null || m_head == null || m_latticeCell <= 0f)
            {
                return;
            }
            var p = m_head.position / m_latticeCell;
            m_lattice.position = new Vector3(Mathf.Round(p.x), Mathf.Round(p.y), Mathf.Round(p.z)) * m_latticeCell;
        }

        // ------------------------------------------------------------------ passthrough colour

        private void SetPassthroughGrey(float amount)
        {
            if (amount <= 0f)
            {
                if (!m_greyApplied)
                {
                    return;
                }
                m_greyApplied = false;
                foreach (var layer in Layers())
                {
                    layer.colorMapEditorType = OVRPassthroughLayer.ColorMapEditorType.None;
                }
                return;
            }
            m_greyApplied = true;
            var t = Mathf.SmoothStep(0f, 1f, amount);
            foreach (var layer in Layers())
            {
                layer.SetBrightnessContrastSaturation(PassthroughBrightness * t, PassthroughContrast * t, PassthroughSaturation * t);
            }
        }

        private OVRPassthroughLayer[] Layers()
        {
            if (m_passthrough == null || m_passthrough.Length == 0 || m_passthrough[0] == null)
            {
                m_passthrough = FindObjectsByType<OVRPassthroughLayer>(FindObjectsSortMode.None);
            }
            return m_passthrough;
        }

        // ------------------------------------------------------------------ markers

        /// <summary>A diamond on the object with its name and distance; dim for things only remembered.</summary>
        private class Marker
        {
            public RectTransform Root;
            public Image Diamond;
            public Image Core;
            public Image Stem;
            public Text Label;
        }

        private void UpdateMarkers(bool show)
        {
            var used = 0;
            if (show)
            {
                var accent = NvStyle.Accent;
                var live = 0;
                foreach (var box in m_ui.m_boxDrawn)
                {
                    if (live >= MaxLiveMarkers)
                    {
                        break;
                    }
                    if (!box.Confirmed || string.IsNullOrEmpty(box.ClassName))
                    {
                        continue;
                    }
                    var distance = Vector3.Distance(m_head.position, box.TargetPosition);
                    Place(used++, box.TargetPosition, $"{box.ClassName.ToUpperInvariant()}  {distance:0.0}M", accent, 1f);
                    live++;
                }

                if (m_memory != null)
                {
                    var remembered = 0;
                    foreach (var spot in m_memory.Sorted())
                    {
                        if (remembered >= MaxMemoryMarkers)
                        {
                            break;
                        }
                        if (Time.time - spot.LastSeen < 1.5f || m_memory.DistanceTo(spot) > MemoryMarkerRange ||
                            NearLiveBox(spot))
                        {
                            continue;   // seen right now (it has a live marker) or too far
                        }
                        Place(used++, spot.Position, $"{spot.Name.ToUpperInvariant()}  {ObjectMemory.Age(spot)} AGO",
                            NvStyle.Muted, 0.55f);
                        remembered++;
                    }
                }
            }
            for (var i = used; i < m_markers.Count; i++)
            {
                if (m_markers[i].Root.gameObject.activeSelf)
                {
                    m_markers[i].Root.gameObject.SetActive(false);
                }
            }
        }

        private bool NearLiveBox(ObjectMemory.Spot spot)
        {
            foreach (var box in m_ui.m_boxDrawn)
            {
                if (box.Confirmed && box.ClassName == spot.Name && Vector3.Distance(box.TargetPosition, spot.Position) < 0.6f)
                {
                    return true;
                }
            }
            return false;
        }

        private void Place(int index, Vector3 position, string text, Color color, float alpha)
        {
            while (m_markers.Count <= index)
            {
                m_markers.Add(BuildMarker());
            }
            var marker = m_markers[index];
            if (!marker.Root.gameObject.activeSelf)
            {
                marker.Root.gameObject.SetActive(true);
            }
            var toMarker = position - m_head.position;
            var distance = toMarker.magnitude;
            // Same apparent size at any distance
            var size = 2f * Mathf.Max(0.3f, distance) * Mathf.Tan(MarkerAngleDeg * 0.5f * Mathf.Deg2Rad);
            marker.Root.SetPositionAndRotation(position,
                Quaternion.LookRotation(toMarker.sqrMagnitude > 1e-4f ? toMarker : m_head.forward, Vector3.up));
            marker.Root.localScale = Vector3.one * (size / MarkerUnits);
            // The diamond turns slowly, the core breathes
            marker.Diamond.rectTransform.localRotation = Quaternion.Euler(0f, 0f, 45f + Mathf.Sin(Time.time * 1.3f + index) * 8f);
            marker.Core.rectTransform.localScale = Vector3.one * (0.85f + 0.15f * Mathf.Sin(Time.time * 4f + index));
            var c = NvStyle.WithAlpha(color, alpha);
            marker.Diamond.color = c;
            marker.Core.color = c;
            marker.Stem.color = NvStyle.WithAlpha(color, alpha * 0.6f);
            marker.Label.color = c;
            marker.Label.text = text;
        }

        private Marker BuildMarker()
        {
            var go = new GameObject("ScanMarker", typeof(RectTransform), typeof(Canvas));
            go.transform.SetParent(m_markerRoot, false);
            var canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            NvStyle.Crisp(canvas);
            canvas.sortingOrder = 88;   // under the memory guidance and the Gemini card
            var root = (RectTransform)go.transform;
            root.sizeDelta = new Vector2(MarkerUnits, MarkerUnits);

            var diamond = NvStyle.ChamferImage("Diamond", root, 4f, NvStyle.Accent, false, 3f);
            diamond.rectTransform.sizeDelta = new Vector2(46f, 46f);
            var core = NvStyle.Solid("Core", root, NvStyle.Accent);
            core.rectTransform.sizeDelta = new Vector2(14f, 14f);
            core.rectTransform.localRotation = Quaternion.Euler(0f, 0f, 45f);

            // A short line from the diamond to the label on the right
            var stem = NvStyle.Solid("Stem", root, NvStyle.Accent);
            stem.rectTransform.sizeDelta = new Vector2(34f, 2f);
            stem.rectTransform.anchoredPosition = new Vector2(48f, 18f);
            stem.rectTransform.localRotation = Quaternion.Euler(0f, 0f, 28f);

            var label = NvStyle.Label("Label", root, 20, NvStyle.Accent);
            label.rectTransform.pivot = new Vector2(0f, 0.5f);
            label.rectTransform.sizeDelta = new Vector2(420f, 28f);
            label.rectTransform.anchoredPosition = new Vector2(66f, 34f);
            label.horizontalOverflow = HorizontalWrapMode.Overflow;

            return new Marker { Root = root, Diamond = diamond, Core = core, Stem = stem, Label = label };
        }
    }
}
