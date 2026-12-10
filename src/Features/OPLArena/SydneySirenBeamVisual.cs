using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

#nullable disable

namespace OPLServerBanners.OPLArena;

// One feathered cone mesh per real spotlight. Nested, low-opacity layers fill
// its cross section; view-dependent fading hides their silhouette. The native
// spotlights illuminate surfaces, independently of this cheap haze substitute.
internal sealed class SydneySirenBeamVisual
{
    private const float HazeHalfDistance = 8f;
    private const float BeamOpacity = 0.055f;
    private readonly MeshRenderer[] _renderers;
    private readonly Mesh[] _meshes;
    private readonly Vector3[] _vertices;
    private readonly Vector3[] _normals;
    private readonly float[] _weights;
    private readonly Vector2[] _uv;
    private readonly Material _material;
    private readonly Texture2D _fade;

    internal SydneySirenBeamVisual(Light[] lights, int layer)
    {
        _renderers = new MeshRenderer[lights.Length];
        _meshes = new Mesh[lights.Length];
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Transparent");
        if (shader == null || lights.Length == 0)
        {
            Debug.LogWarning("[SydneyTLANArena] No transparent shader is available for the red siren cones.");
            return;
        }

        float length = Mathf.Max(1f, lights[0].range);
        _fade = CreateFade(length);
        _material = new Material(shader)
        {
            name = "Sydney Siren Additive Red Cones (Runtime)",
            renderQueue = 2990,
            globalIlluminationFlags = MaterialGlobalIlluminationFlags.None
        };
        SetFloat("_Surface", 1f);
        SetFloat("_Blend", 2f);
        SetFloat("_AlphaClip", 0f);
        SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
        SetFloat("_DstBlend", (float)BlendMode.One);
        SetFloat("_SrcBlendAlpha", (float)BlendMode.Zero);
        SetFloat("_DstBlendAlpha", (float)BlendMode.One);
        SetFloat("_ZWrite", 0f);
        SetFloat("_ZTest", (float)CompareFunction.LessEqual);
        SetFloat("_Cull", (float)CullMode.Off);
        _material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        _material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        _material.DisableKeyword("_ALPHAMODULATE_ON");
        _material.DisableKeyword("_ALPHATEST_ON");
        _material.SetOverrideTag("RenderType", "Transparent");
        if (_material.HasProperty("_BaseMap")) _material.SetTexture("_BaseMap", _fade);
        if (_material.HasProperty("_MainTex")) _material.SetTexture("_MainTex", _fade);

        const int segments = 32;
        const int rings = 24;
        const int layers = 4;
        _vertices = new Vector3[segments * rings * layers];
        _normals = new Vector3[_vertices.Length];
        _weights = new float[_vertices.Length];
        _uv = new Vector2[_vertices.Length];
        int[] triangles = new int[layers * (rings - 1) * segments * 6];
        float slope = Mathf.Tan(lights[0].spotAngle * 0.5f * Mathf.Deg2Rad);
        int triangle = 0;
        for (int shell = 0; shell < layers; shell++)
        {
            float fraction = (shell + 1f) / layers;
            float shellSlope = slope * fraction;
            for (int ring = 0; ring < rings; ring++)
            {
                // More rings near the source keep the feathering smooth where
                // the beam is visible, while retaining the full arena reach.
                float along = ring / (float)(rings - 1);
                float distance = length * along * along;
                float radius = 0.02f + shellSlope * distance;
                for (int segment = 0; segment < segments; segment++)
                {
                    float angle = segment * (2f * Mathf.PI / segments);
                    Vector3 radial = new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0f);
                    int index = (shell * rings + ring) * segments + segment;
                    _vertices[index] = radial * radius + Vector3.forward * distance;
                    _normals[index] = new Vector3(radial.x, radial.y, -shellSlope).normalized;
                    _weights[index] = (1f - fraction * 0.8f) / layers;
                    _uv[index] = new Vector2(distance / length, 0.25f);
                    if (ring == rings - 1) continue;
                    int next = (shell * rings + ring) * segments + (segment + 1) % segments;
                    triangles[triangle++] = index;
                    triangles[triangle++] = next;
                    triangles[triangle++] = index + segments;
                    triangles[triangle++] = next;
                    triangles[triangle++] = next + segments;
                    triangles[triangle++] = index + segments;
                }
            }
        }

        for (int i = 0; i < lights.Length; i++)
        {
            GameObject beam = new GameObject("SydneyGoalSirenSoftCone_" + i) { layer = layer };
            beam.transform.SetParent(lights[i].transform, false);
            Vector3 scale = lights[i].transform.lossyScale;
            beam.transform.localScale = new Vector3(
                1f / Mathf.Max(0.001f, Mathf.Abs(scale.x)),
                1f / Mathf.Max(0.001f, Mathf.Abs(scale.y)),
                1f / Mathf.Max(0.001f, Mathf.Abs(scale.z)));
            Mesh mesh = new Mesh { name = "Sydney Beacon Feathered Cone (Runtime)" };
            mesh.MarkDynamic();
            mesh.vertices = _vertices;
            mesh.uv = _uv;
            mesh.triangles = triangles;
            mesh.RecalculateBounds();
            _meshes[i] = mesh;
            beam.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer renderer = beam.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = _material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            renderer.allowOcclusionWhenDynamic = false;
            renderer.enabled = false;
            _renderers[i] = renderer;
        }
    }

    internal void SetActive(bool active, float multiplier)
    {
        UpdateGlow(active ? multiplier : 0f, 1f);
        foreach (MeshRenderer renderer in _renderers)
        {
            if (renderer != null) renderer.enabled = active;
        }
    }

    internal void UpdateView(Camera camera)
    {
        if (camera == null || _vertices == null) return;
        for (int i = 0; i < _renderers.Length; i++)
        {
            if (_renderers[i] == null || !_renderers[i].enabled) continue;
            Vector3 eye = _renderers[i].transform.InverseTransformPoint(camera.transform.position);
            for (int vertex = 0; vertex < _vertices.Length; vertex++)
            {
                Vector3 view = (eye - _vertices[vertex]).normalized;
                float facing = Mathf.Abs(Vector3.Dot(view, _normals[vertex]));
                // Tangent faces disappear. The remaining layers overlap softly
                // instead of exposing a hard outline or a flat billboard.
                // Map alpha to the centres of the two texture rows; values
                // below V=.25 would otherwise clamp to the transparent row.
                _uv[vertex].y = 0.25f + 0.5f * _weights[vertex] * facing * facing;
            }
            _meshes[i].uv = _uv;
        }
    }

    internal void UpdateGlow(float multiplier, float pulse)
    {
        float intensity = Mathf.Clamp(multiplier, 0f, SydneyAdapterConfig.MaxSirenIntensity) *
            Mathf.Lerp(0.9f, 1f, Mathf.InverseLerp(0.6f, 1f, pulse));
        Color colour = new Color(1.2f * intensity, 0.164706f * intensity, 0.101961f * intensity, BeamOpacity);
        if (_material == null) return;
        if (_material.HasProperty("_BaseColor")) _material.SetColor("_BaseColor", colour);
        if (_material.HasProperty("_Color")) _material.SetColor("_Color", colour);
    }

    internal void MaintainMaterials()
    {
        foreach (MeshRenderer renderer in _renderers)
        {
            if (renderer != null && renderer.sharedMaterial != _material) renderer.sharedMaterial = _material;
        }
    }

    internal void Dispose()
    {
        for (int i = 0; i < _renderers.Length; i++)
        {
            if (_renderers[i] != null) Object.Destroy(_renderers[i].gameObject);
            if (_meshes[i] != null) Object.Destroy(_meshes[i]);
        }
        if (_material != null) Object.Destroy(_material);
        if (_fade != null) Object.Destroy(_fade);
    }

    private void SetFloat(string property, float value)
    {
        if (_material.HasProperty(property)) _material.SetFloat(property, value);
    }

    private static Texture2D CreateFade(float length)
    {
        const int width = 1024;
        // U contains distance falloff; V encodes per-vertex view feathering.
        // Half precision retains the faint tail when intensity is increased.
        Texture2D texture = new Texture2D(width, 2, TextureFormat.RGBAHalf, false, true)
        {
            name = "Sydney Siren Cone Distance Fade (Runtime)",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };
        Color[] pixels = new Color[width * 2];
        for (int x = 0; x < width; x++)
        {
            float along = x / (float)(width - 1);
            float metres = along * length;
            float ratio = metres / HazeHalfDistance;
            float attenuation = 1f / (1f + ratio * ratio);
            float sourceFade = Mathf.SmoothStep(0f, 1f, metres / 0.15f);
            float endFade = Mathf.SmoothStep(0f, 1f, (1f - along) / 0.2f);
            pixels[x] = new Color(1f, 1f, 1f, 0f);
            pixels[width + x] = new Color(1f, 1f, 1f, attenuation * sourceFade * endFade);
        }
        texture.SetPixels(pixels);
        texture.Apply(false, true);
        return texture;
    }
}
