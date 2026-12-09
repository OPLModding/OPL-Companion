using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

#nullable disable

namespace OPLServerBanners.OPLArena;

// The shipped gameplay scene's Realtime/Directional Light points straight down
// (local rotation 90, 0, 0). Project the existing stick mesh in that direction
// so TLAN's moving sun/night key cannot change the stick's shadow footprint.
internal sealed class SydneyStickShadows : MonoBehaviour
{
    private const float ScanInterval = 0.5f;
    private static readonly FieldInfo StickRendererField = AccessTools.Field(typeof(StickMesh), "stickMeshRenderer");
    private readonly Dictionary<Stick, ShadowEntry> _sticks = new Dictionary<Stick, ShadowEntry>();
    private readonly List<Stick> _removed = new List<Stick>();
    private Material _material;
    private Renderer _ice;
    private float _nextScan;

    private sealed class ShadowEntry
    {
        internal MeshRenderer Source;
        internal MeshFilter Filter;
        internal Renderer[] Renderers;
        internal ShadowCastingMode[] OriginalCasting;
        internal bool Suppressed;

        internal void Restore()
        {
            if (!Suppressed) return;
            for (int i = 0; i < Renderers.Length; i++)
            {
                if (Renderers[i] != null) Renderers[i].shadowCastingMode = OriginalCasting[i];
            }
            Suppressed = false;
        }

        internal void Suppress()
        {
            // Also cover hidden tape meshes so changing tape cannot introduce
            // a second, sun-dependent shadow over the fixed silhouette.
            for (int i = 0; i < Renderers.Length; i++)
            {
                if (Renderers[i] != null) Renderers[i].shadowCastingMode = ShadowCastingMode.Off;
            }
            Suppressed = true;
        }
    }

    private void Awake()
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
        if (shader == null || !shader.isSupported || StickRendererField == null)
        {
            Debug.LogWarning("[SydneyTLANArena] Fixed stick shadows unavailable; retaining native stick shadow casting.");
            enabled = false;
            return;
        }

        _material = new Material(shader)
        {
            name = "Sydney Fixed Base-Game Stick Shadow (Runtime)",
            renderQueue = 3100
        };
        _material.SetOverrideTag("RenderType", "Transparent");
        _material.SetFloat("_Surface", 1f);
        _material.SetFloat("_Blend", 0f);
        _material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
        _material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
        _material.SetInt("_ZWrite", 0);
        // Cull the lower-facing triangles so a closed mesh does not blend the
        // same silhouette twice when its top and underside are flattened.
        _material.SetInt("_Cull", (int)CullMode.Back);
        _material.SetTexture("_BaseMap", Texture2D.whiteTexture);
        _material.SetColor("_BaseColor", new Color(0f, 0f, 0f, 0.32f));
        _material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        _material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        _material.DisableKeyword("_ALPHAMODULATE_ON");
        _material.SetShaderPassEnabled("ShadowCaster", false);
        Debug.Log("[SydneyTLANArena] Fixed downward stick shadows enabled independently of TLAN sunlight and floodlight intensity.");
    }

    private void LateUpdate()
    {
        if (_material == null) return;
        if (!TlanSydneyAdapter.IsOplArenaEnabled())
        {
            RestoreAll();
            return;
        }

        if (Time.unscaledTime >= _nextScan)
        {
            _nextScan = Time.unscaledTime + ScanInterval;
            ScanSticks();
            if (_ice == null)
            {
                Renderer[] renderers = Object.FindObjectsByType<Renderer>();
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer candidate = renderers[i];
                    if (candidate != null && candidate.enabled && candidate.gameObject.name == "Ice Top")
                    {
                        _ice = candidate;
                        break;
                    }
                }
            }
        }

        float planeHeight = _ice != null ? _ice.bounds.max.y + 0.003f : 0.015f;
        Matrix4x4 projection = CreateProjection(planeHeight);
        foreach (ShadowEntry entry in _sticks.Values)
        {
            if (entry.Source == null || entry.Filter == null || entry.Filter.sharedMesh == null)
            {
                entry.Restore();
                continue;
            }
            if (!entry.Source.enabled || !entry.Source.gameObject.activeInHierarchy) continue;
            // Puck's field is centred on the origin. Skip parked/off-rink sticks.
            Vector3 centre = entry.Source.bounds.center;
            if (Mathf.Abs(centre.x) > 31f || Mathf.Abs(centre.z) > 45f)
            {
                entry.Restore();
                continue;
            }

            entry.Suppress();
            Mesh mesh = entry.Filter.sharedMesh;
            Matrix4x4 matrix = projection * entry.Source.localToWorldMatrix;
            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
            {
                Graphics.DrawMesh(mesh, matrix, _material, entry.Source.gameObject.layer, null,
                    submesh, null, ShadowCastingMode.Off, false, null, LightProbeUsage.Off);
            }
        }
    }

    internal static Matrix4x4 CreateProjection(float planeHeight)
    {
        Matrix4x4 projection = Matrix4x4.identity;
        projection.m11 = 0f;
        projection.m13 = planeHeight;
        return projection;
    }

    private void ScanSticks()
    {
        _removed.Clear();
        foreach (var pair in _sticks)
        {
            if (pair.Key == null || pair.Value.Source == null) _removed.Add(pair.Key);
        }
        for (int i = 0; i < _removed.Count; i++)
        {
            _sticks[_removed[i]].Restore();
            _sticks.Remove(_removed[i]);
        }

        Stick[] sticks = Object.FindObjectsByType<Stick>();
        for (int i = 0; i < sticks.Length; i++)
        {
            Stick stick = sticks[i];
            if (_sticks.ContainsKey(stick) || stick.StickMesh == null) continue;
            MeshRenderer source = StickRendererField.GetValue(stick.StickMesh) as MeshRenderer;
            MeshFilter filter = source == null ? null : source.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null) continue;
            Renderer[] renderers = stick.StickMesh.GetComponentsInChildren<Renderer>(true);
            var entry = new ShadowEntry
            {
                Source = source,
                Filter = filter,
                Renderers = renderers,
                OriginalCasting = new ShadowCastingMode[renderers.Length]
            };
            for (int j = 0; j < renderers.Length; j++) entry.OriginalCasting[j] = renderers[j].shadowCastingMode;
            _sticks.Add(stick, entry);
        }
    }

    private void RestoreAll()
    {
        foreach (ShadowEntry entry in _sticks.Values) entry.Restore();
    }

    private void OnDisable()
    {
        RestoreAll();
    }

    private void OnDestroy()
    {
        RestoreAll();
        if (_material != null) Object.Destroy(_material);
    }
}
