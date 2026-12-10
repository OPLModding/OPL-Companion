using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

#nullable disable

namespace OPLServerBanners.OPLArena;

// Camera-facing, feathered haze suggests light in the air without a hard cone
// surface. The two real spotlights handle illumination of the surroundings.
internal sealed class SydneySirenBeamVisual
{
    private const float HazeHalfDistance = 8f;
    private const float BeamOpacity = 0.065f;
    private readonly LineRenderer[] _renderers;
    private readonly Material _material;
    private readonly Texture2D _fade;

    internal SydneySirenBeamVisual(Light[] lights, int layer)
    {
        _renderers = new LineRenderer[lights.Length];
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Transparent");
        if (shader == null)
        {
            Debug.LogWarning("[SydneyTLANArena] No transparent beam shader is available for the red siren haze.");
            return;
        }

        // Match the arena-sized spotlight envelope. Distance fading is defined
        // in metres, so brightness changes visible reach without moving a cap.
        float length = Mathf.Max(1f, lights[0].range);
        _fade = CreateFade(length);
        _material = new Material(shader)
        {
            name = "Sydney Siren Soft Red Haze (Runtime)",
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
        // Both beams use the same two-sided material. Their feathered cross
        // section is symmetric when a camera crosses the rotating beam axis.
        SetFloat("_Cull", (float)CullMode.Off);
        _material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        _material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        _material.DisableKeyword("_ALPHAMODULATE_ON");
        _material.DisableKeyword("_ALPHATEST_ON");
        _material.SetOverrideTag("RenderType", "Transparent");
        if (_material.HasProperty("_BaseMap")) _material.SetTexture("_BaseMap", _fade);
        if (_material.HasProperty("_MainTex")) _material.SetTexture("_MainTex", _fade);
        for (int i = 0; i < lights.Length; i++)
        {
            GameObject beam = new GameObject("SydneyGoalSirenSoftBeam_" + i) { layer = layer };
            // Each visual shares its spotlight's origin/direction and inherits
            // the common rotor's rotation, including a paused speed slider.
            beam.transform.SetParent(lights[i].transform, false);
            Vector3 scale = lights[i].transform.lossyScale;
            beam.transform.localScale = new Vector3(
                1f / Mathf.Max(0.001f, Mathf.Abs(scale.x)),
                1f / Mathf.Max(0.001f, Mathf.Abs(scale.y)),
                1f / Mathf.Max(0.001f, Mathf.Abs(scale.z)));
            LineRenderer renderer = beam.AddComponent<LineRenderer>();
            renderer.sharedMaterial = _material;
            renderer.useWorldSpace = false;
            renderer.alignment = LineAlignment.View;
            renderer.textureMode = LineTextureMode.Stretch;
            renderer.generateLightingData = false;
            renderer.numCapVertices = 0;
            renderer.numCornerVertices = 0;
            renderer.startColor = Color.white;
            renderer.endColor = Color.white;
            renderer.startWidth = 0.05f;
            renderer.endWidth = 2f * Mathf.Tan(lights[i].spotAngle * 0.5f * Mathf.Deg2Rad) * length;
            renderer.positionCount = 2;
            renderer.SetPosition(0, Vector3.zero);
            renderer.SetPosition(1, Vector3.forward * length);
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
        float intensity = Mathf.Clamp(multiplier, 0f, SydneyAdapterConfig.MaxSirenIntensity);
        UpdateGlow(active ? intensity : 0f, 1f);
        foreach (LineRenderer renderer in _renderers)
        {
            if (renderer != null) renderer.enabled = active && intensity > 0f;
        }
    }

    internal void UpdateGlow(float multiplier, float pulse)
    {
        float intensity = Mathf.Clamp(multiplier, 0f, SydneyAdapterConfig.MaxSirenIntensity) * Mathf.Clamp(pulse, 0.88f, 1f);
        Color colour = new Color(1.2f * intensity, 0f, 0f, BeamOpacity);
        if (_material != null)
        {
            if (_material.HasProperty("_BaseColor")) _material.SetColor("_BaseColor", colour);
            if (_material.HasProperty("_Color")) _material.SetColor("_Color", colour);
        }
    }

    internal void MaintainMaterials()
    {
        foreach (LineRenderer renderer in _renderers)
        {
            if (renderer != null && renderer.sharedMaterial != _material) renderer.sharedMaterial = _material;
        }
    }

    internal void Dispose()
    {
        foreach (LineRenderer renderer in _renderers)
        {
            if (renderer != null) Object.Destroy(renderer.gameObject);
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
        const int height = 64;
        Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false, true)
        {
            name = "Sydney Siren Radial and Distance Fade (Runtime)",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };
        Color[] pixels = new Color[width * height];
        for (int y = 0; y < height; y++)
        {
            float across = Mathf.Abs(y / (float)(height - 1) * 2f - 1f);
            // A soft core and fully transparent edges remove the outline of
            // the beam geometry. No moving texture/noise is needed for this.
            float radial = Mathf.Exp(-4f * across * across) *
                           (1f - Mathf.SmoothStep(0f, 1f, (across - 0.4f) / 0.6f));
            for (int x = 0; x < width; x++)
            {
                // LineRenderer stretches U along the beam and V across it.
                float along = x / (float)(width - 1);
                float metres = along * length;
                float ratio = metres / HazeHalfDistance;
                // A softened inverse-square falloff has no nearby endpoint.
                // Multiplying brightness in UpdateGlow naturally reveals more
                // of the distant tail at higher settings. The final fade lies
                // outside the authored arena and prevents a terminal edge.
                float attenuation = 1f / (1f + ratio * ratio);
                float sourceFade = Mathf.SmoothStep(0f, 1f, metres / 0.15f);
                float envelopeFade = Mathf.SmoothStep(0f, 1f, (1f - along) / 0.2f);
                pixels[y * width + x] = new Color(1f, 1f, 1f, radial * sourceFade * attenuation * envelopeFade);
            }
        }
        texture.SetPixels(pixels);
        texture.Apply(false, true);
        return texture;
    }

}
