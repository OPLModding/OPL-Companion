using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

#nullable disable

namespace OPLServerBanners.OPLArena;

// Spotlights illuminate surfaces but do not draw their cone in the air.
// Render both visible cones independently of per-object real-light selection.
internal sealed class SydneySirenBeamVisual
{
    private const int Segments = 24;
    private const int Rings = 12;
    private const float VisibleLength = 4f;
    private const float ConeOpacity = 0.045f;
    private readonly MeshRenderer[] _renderers;
    private readonly Mesh _mesh;
    private readonly Material _material;
    private readonly Texture2D _fade;

    internal SydneySirenBeamVisual(Light[] lights, int layer)
    {
        _renderers = new MeshRenderer[lights.Length];
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Transparent");
        if (shader == null)
        {
            Debug.LogWarning("[SydneyTLANArena] No transparent beam shader is available for the red siren cones.");
            return;
        }

        _fade = CreateFade();
        _material = new Material(shader)
        {
            name = "Sydney Siren Visible Red Cones (Runtime)",
            renderQueue = 2990,
            globalIlluminationFlags = MaterialGlobalIlluminationFlags.None
        };
        SetFloat("_Surface", 1f);
        SetFloat("_Blend", 2f);
        SetFloat("_AlphaClip", 0f);
        SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
        // Faint additive haze adds red light without darkening the background.
        SetFloat("_DstBlend", (float)BlendMode.One);
        SetFloat("_SrcBlendAlpha", (float)BlendMode.Zero);
        SetFloat("_DstBlendAlpha", (float)BlendMode.One);
        SetFloat("_ZWrite", 0f);
        SetFloat("_ZTest", (float)CompareFunction.LessEqual);
        // The viewer can see either side or be inside a cone. Both are drawn
        // with the same material; neither disappears because of face culling.
        SetFloat("_Cull", (float)CullMode.Off);
        _material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        _material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        _material.DisableKeyword("_ALPHAMODULATE_ON");
        _material.DisableKeyword("_ALPHATEST_ON");
        _material.SetOverrideTag("RenderType", "Transparent");
        if (_material.HasProperty("_BaseMap")) _material.SetTexture("_BaseMap", _fade);
        if (_material.HasProperty("_MainTex")) _material.SetTexture("_MainTex", _fade);
        _mesh = CreateCone(VisibleLength, lights[0].spotAngle);

        for (int i = 0; i < lights.Length; i++)
        {
            GameObject cone = new GameObject("SydneyGoalSirenVisibleCone_" + i) { layer = layer };
            // Each visual shares its spotlight's origin/direction and inherits
            // the common rotor's rotation, including a paused speed slider.
            cone.transform.SetParent(lights[i].transform, false);
            Vector3 scale = lights[i].transform.lossyScale;
            cone.transform.localScale = new Vector3(
                1f / Mathf.Max(0.001f, Mathf.Abs(scale.x)),
                1f / Mathf.Max(0.001f, Mathf.Abs(scale.y)),
                1f / Mathf.Max(0.001f, Mathf.Abs(scale.z)));
            cone.AddComponent<MeshFilter>().sharedMesh = _mesh;
            MeshRenderer renderer = cone.AddComponent<MeshRenderer>();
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
        float intensity = Mathf.Clamp(multiplier, 0f, 3f);
        UpdateGlow(active ? intensity : 0f, 1f);
        foreach (MeshRenderer renderer in _renderers)
        {
            if (renderer != null) renderer.enabled = active && intensity > 0f;
        }
    }

    internal void UpdateGlow(float multiplier, float pulse)
    {
        float intensity = Mathf.Clamp(multiplier, 0f, 3f) * Mathf.Clamp(pulse, 0.88f, 1f);
        Color colour = new Color(1.2f * intensity, 0f, 0f, ConeOpacity);
        if (_material != null)
        {
            if (_material.HasProperty("_BaseColor")) _material.SetColor("_BaseColor", colour);
            if (_material.HasProperty("_Color")) _material.SetColor("_Color", colour);
        }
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
        foreach (MeshRenderer renderer in _renderers)
        {
            if (renderer != null) Object.Destroy(renderer.gameObject);
        }
        if (_mesh != null) Object.Destroy(_mesh);
        if (_material != null) Object.Destroy(_material);
        if (_fade != null) Object.Destroy(_fade);
    }

    private void SetFloat(string property, float value)
    {
        if (_material.HasProperty(property)) _material.SetFloat(property, value);
    }

    private static Texture2D CreateFade()
    {
        const int height = 128;
        Texture2D texture = new Texture2D(1, height, TextureFormat.RGBA32, false, true)
        {
            name = "Sydney Siren Cone Fade (Runtime)",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };
        Color[] pixels = new Color[height];
        for (int i = 0; i < height; i++)
        {
            float t = i / (float)(height - 1);
            // Fade in just beyond the bar, then decay smoothly to an open,
            // transparent end. There is no opaque cap or glowing end disc.
            float alpha = Mathf.SmoothStep(0f, 1f, t / 0.04f) * Mathf.Pow(1f - t, 1.8f);
            pixels[i] = new Color(1f, 1f, 1f, alpha);
        }
        texture.SetPixels(pixels);
        texture.Apply(false, true);
        return texture;
    }

    private static Mesh CreateCone(float length, float angle)
    {
        Vector3[] vertices = new Vector3[(Rings + 1) * (Segments + 1)];
        Vector2[] uv = new Vector2[vertices.Length];
        int[] triangles = new int[Rings * Segments * 6];
        float endRadius = Mathf.Tan(angle * 0.5f * Mathf.Deg2Rad) * length;
        for (int ring = 0; ring <= Rings; ring++)
        {
            float t = ring / (float)Rings;
            float radius = Mathf.Lerp(0.025f, endRadius, t);
            for (int segment = 0; segment <= Segments; segment++)
            {
                float u = segment / (float)Segments;
                float radians = u * Mathf.PI * 2f;
                int index = ring * (Segments + 1) + segment;
                vertices[index] = new Vector3(Mathf.Cos(radians) * radius, Mathf.Sin(radians) * radius, t * length);
                uv[index] = new Vector2(u, t);
            }
        }
        int triangle = 0;
        for (int ring = 0; ring < Rings; ring++)
        {
            for (int segment = 0; segment < Segments; segment++)
            {
                int a = ring * (Segments + 1) + segment;
                int b = a + Segments + 1;
                triangles[triangle++] = a;
                triangles[triangle++] = b;
                triangles[triangle++] = a + 1;
                triangles[triangle++] = a + 1;
                triangles[triangle++] = b;
                triangles[triangle++] = b + 1;
            }
        }
        Mesh mesh = new Mesh { name = "Sydney Siren Visible Cone (Runtime)" };
        mesh.vertices = vertices;
        mesh.uv = uv;
        mesh.triangles = triangles;
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }
}
