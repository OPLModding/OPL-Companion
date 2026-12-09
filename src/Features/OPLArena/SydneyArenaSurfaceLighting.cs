using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

#nullable disable

namespace OPLServerBanners.OPLArena;

// Crowd fill is independent of camera-based spotlight selection. The live game
// ice is outside the Sydney prefab, so its reflection tuning is handled here.
internal sealed class SydneyArenaSurfaceLighting : MonoBehaviour
{
    private readonly List<CrowdEntry> _crowd = new List<CrowdEntry>();
    private readonly Dictionary<Material, Material> _crowdMaterials = new Dictionary<Material, Material>();
    private readonly List<IceEntry> _ice = new List<IceEntry>();
    private Light[] _lights;
    private bool _filterIce;
    private float _nextPoll;
    private float _nextScan;
    private bool? _crowdApplied;
    private int _crowdLayer = -1;
    private int _originalCrowdLayerMask;
    private readonly List<Camera> _adjustedCameras = new List<Camera>();

    private sealed class CrowdEntry
    {
        internal Renderer Renderer;
        internal Material[] OriginalMaterials;
        internal Material[] FillMaterials;
        internal uint OriginalLayers;
        internal int OriginalGameObjectLayer;
    }

    private sealed class IceEntry
    {
        internal Renderer Renderer;
        internal int Slot;
        internal Material Material;
        internal float Specular;
        internal bool SpecularOff;
        internal bool HasBlock;
        internal MaterialPropertyBlock OriginalBlock;
        internal readonly MaterialPropertyBlock WorkingBlock = new MaterialPropertyBlock();

        internal void Restore()
        {
            if (Material != null)
            {
                if (Material.HasProperty("_SpecularHighlights")) Material.SetFloat("_SpecularHighlights", Specular);
                if (SpecularOff) Material.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
                else Material.DisableKeyword("_SPECULARHIGHLIGHTS_OFF");
            }
            if (Renderer != null) Renderer.SetPropertyBlock(HasBlock ? OriginalBlock : null, Slot);
        }
    }

    public void Initialize(GameObject arenaRoot, Light[] lights, bool filterIce)
    {
        _lights = lights;
        _filterIce = filterIce;
        _crowdLayer = FindUnusedLayer();
        foreach (Renderer renderer in arenaRoot.GetComponentsInChildren<Renderer>(true))
        {
            if (!IsCrowd(renderer)) continue;
            var entry = new CrowdEntry
            {
                Renderer = renderer,
                OriginalMaterials = renderer.sharedMaterials,
                OriginalLayers = renderer.renderingLayerMask,
                OriginalGameObjectLayer = renderer.gameObject.layer
            };
            entry.FillMaterials = (Material[])entry.OriginalMaterials.Clone();
            for (int i = 0; i < entry.FillMaterials.Length; i++)
            {
                Material original = entry.FillMaterials[i];
                if (original == null || !original.HasProperty("_EmissionColor")) continue;
                if (!_crowdMaterials.TryGetValue(original, out Material fill))
                {
                    fill = new Material(original) { name = original.name + " (Sydney steady crowd fill)" };
                    Texture albedo = original.HasProperty("_BaseMap") ? original.GetTexture("_BaseMap") : null;
                    if (albedo != null && fill.HasProperty("_EmissionMap"))
                    {
                        fill.SetTexture("_EmissionMap", albedo);
                        fill.SetTextureScale("_EmissionMap", original.GetTextureScale("_BaseMap"));
                        fill.SetTextureOffset("_EmissionMap", original.GetTextureOffset("_BaseMap"));
                    }
                    fill.EnableKeyword("_EMISSION");
                    fill.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
                    _crowdMaterials.Add(original, fill);
                }
                entry.FillMaterials[i] = fill;
            }
            _crowd.Add(entry);
            _originalCrowdLayerMask |= 1 << entry.OriginalGameObjectLayer;
        }
        if (_crowd.Count > 0 && _crowdLayer >= 0)
        {
            int mask = ~(1 << _crowdLayer);
            foreach (Light light in GetComponentsInChildren<Light>(true)) light.cullingMask &= mask;
            SydneyFloodlightIntensity controller = GetComponent<SydneyFloodlightIntensity>();
            if (controller != null) controller.SetCullingMask(mask);
        }
        Debug.Log("[SydneyTLANArena] Steady textured floodlight fill prepared for " + _crowd.Count + " crowd renderer(s); live ice reflection filter=" + filterIce + ".");
    }

    private static int FindUnusedLayer()
    {
        var occupied = new HashSet<int>();
        foreach (Transform node in Object.FindObjectsByType<Transform>(FindObjectsInactive.Include)) occupied.Add(node.gameObject.layer);
        // Leave layer 31 available for TLAN's existing glass isolation.
        for (int layer = 30; layer >= 8; layer--)
        {
            if (string.IsNullOrEmpty(LayerMask.LayerToName(layer)) && !occupied.Contains(layer)) return layer;
        }
        Debug.LogWarning("[SydneyTLANArena] No spare crowd isolation layer; steady fill remains enabled but mast exclusion may be limited by the pipeline's rendering-layer support.");
        return -1;
    }

    private static bool IsCrowd(Renderer renderer)
    {
        if (renderer == null) return false;
        for (Transform node = renderer.transform; node != null; node = node.parent)
        {
            string name = node.name;
            if (name.StartsWith("Crowd", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Spectator", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private void LateUpdate()
    {
        if (Time.unscaledTime < _nextPoll) return;
        _nextPoll = Time.unscaledTime + 0.1f;
        bool active = TlanSydneyAdapter.IsOplArenaEnabled();
        if (active && _crowdLayer >= 0)
        {
            foreach (Camera camera in Camera.allCameras)
            {
                if ((camera.cullingMask & _originalCrowdLayerMask) == 0 || (camera.cullingMask & (1 << _crowdLayer)) != 0) continue;
                camera.cullingMask |= 1 << _crowdLayer;
                if (!_adjustedCameras.Contains(camera)) _adjustedCameras.Add(camera);
            }
        }
        if (_filterIce && Time.unscaledTime >= _nextScan)
        {
            _nextScan = Time.unscaledTime + 1f;
            RefreshIce();
        }

        float intensity = 0f;
        Color colour = Color.white;
        if (active && _lights != null)
        {
            foreach (Light light in _lights)
            {
                if (light == null || !light.enabled || light.intensity <= intensity) continue;
                intensity = light.intensity;
                colour = light.color;
            }
        }
        float amount = SydneyLightingSchedule.IntensityFraction(intensity);
        if (_crowdApplied != active)
        {
            foreach (CrowdEntry entry in _crowd)
            {
                if (entry.Renderer == null) continue;
                entry.Renderer.sharedMaterials = active ? entry.FillMaterials : entry.OriginalMaterials;
                entry.Renderer.gameObject.layer = active && _crowdLayer >= 0 ? _crowdLayer : entry.OriginalGameObjectLayer;
                // Retain sunlight and its shadows; replace the moving mast patches
                // with the uniform, textured fill below.
                entry.Renderer.renderingLayerMask = active ? (entry.OriginalLayers | 1u) & ~6u : entry.OriginalLayers;
            }
            _crowdApplied = active;
        }
        if (!active) RestoreCameras();
        foreach (var pair in _crowdMaterials)
        {
            Material original = pair.Key;
            if (original == null) continue;
            Color originalEmission = original.GetColor("_EmissionColor");
            Color tint = original.HasProperty("_BaseColor") ? original.GetColor("_BaseColor") : Color.white;
            pair.Value.SetColor("_EmissionColor", originalEmission + colour * tint * (0.6f * amount));
        }

        foreach (IceEntry entry in _ice)
        {
            if (!active || amount <= 0f)
            {
                entry.Restore();
                continue;
            }
            if (entry.Material == null || entry.Renderer == null) continue;
            // Suppress direct-light hotspots, and broaden environment highlights
            // without overwriting the smoothness selected in the reskin menu.
            if (entry.Material.HasProperty("_SpecularHighlights")) entry.Material.SetFloat("_SpecularHighlights", 0f);
            entry.Material.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
            entry.Renderer.GetPropertyBlock(entry.WorkingBlock, entry.Slot);
            if (entry.Material.HasProperty("_Smoothness"))
            {
                float selected = entry.Material.GetFloat("_Smoothness");
                entry.WorkingBlock.SetFloat("_Smoothness", SydneyLightingSchedule.ReflectionSmoothness(selected, intensity));
            }
            entry.Renderer.SetPropertyBlock(entry.WorkingBlock, entry.Slot);
        }
    }

    private void RefreshIce()
    {
        // Restore before rebinding, including when a reskin mod replaced a
        // material since the previous scan. Only two live ice meshes are needed.
        foreach (IceEntry entry in _ice) entry.Restore();
        _ice.Clear();
        foreach (Renderer renderer in Object.FindObjectsByType<Renderer>())
        {
            if (renderer == null || (renderer.name != "Ice Top" && renderer.name != "Ice Bottom")) continue;
            Material[] materials = renderer.materials;
            for (int slot = 0; slot < materials.Length; slot++)
            {
                Material material = materials[slot];
                if (material == null || !material.HasProperty("_Smoothness")) continue;
                var block = new MaterialPropertyBlock();
                renderer.GetPropertyBlock(block, slot);
                _ice.Add(new IceEntry
                {
                    Renderer = renderer, Slot = slot, Material = material,
                    Specular = material.HasProperty("_SpecularHighlights") ? material.GetFloat("_SpecularHighlights") : 1f,
                    SpecularOff = material.IsKeywordEnabled("_SPECULARHIGHLIGHTS_OFF"),
                    OriginalBlock = block, HasBlock = !block.isEmpty
                });
            }
        }
    }

    private void OnDisable()
    {
        _crowdApplied = null;
        foreach (IceEntry entry in _ice) entry.Restore();
        foreach (CrowdEntry entry in _crowd)
        {
            if (entry.Renderer == null) continue;
            entry.Renderer.sharedMaterials = entry.OriginalMaterials;
            entry.Renderer.renderingLayerMask = entry.OriginalLayers;
            entry.Renderer.gameObject.layer = entry.OriginalGameObjectLayer;
        }
        RestoreCameras();
    }

    private void RestoreCameras()
    {
        if (_crowdLayer >= 0)
        {
            foreach (Camera camera in _adjustedCameras)
            {
                if (camera != null) camera.cullingMask &= ~(1 << _crowdLayer);
            }
        }
        _adjustedCameras.Clear();
    }

    private void OnDestroy()
    {
        OnDisable();
        foreach (Material material in _crowdMaterials.Values) Object.Destroy(material);
    }
}
