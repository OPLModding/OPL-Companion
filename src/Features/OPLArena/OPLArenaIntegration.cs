using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

#nullable disable

namespace OPLServerBanners.OPLArena;

public static class OPLArenaIntegration
{
    private static GameObject _bootstrapObject;

    public static void Initialize()
    {
        TlanSydneyAdapter.TryInstallPatch();

        _bootstrapObject = new GameObject("SydneyTLANArenaAdapter");
        UnityEngine.Object.DontDestroyOnLoad(_bootstrapObject);
        _bootstrapObject.AddComponent<TlanSydneyBootstrap>();
    }

    public static void Shutdown()
    {
        TlanSydneyAdapter.Shutdown();

        if (_bootstrapObject != null)
        {
            UnityEngine.Object.Destroy(_bootstrapObject);
            _bootstrapObject = null;
        }
    }
}

internal sealed class TlanSydneyBootstrap : MonoBehaviour
{
    // The old implementation performed UI and menu-preview polling from Update.
    // In a profiler this became a measurable per-frame cost, despite the actual
    // work being needed only when a scene changes or TLAN becomes available.
    private static TlanSydneyBootstrap _instance;
    private Coroutine _patchInstallRoutine;
    private Coroutine _sceneRefreshRoutine;

    private void Awake()
    {
        _instance = this;
    }

    private void OnEnable()
    {
        UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
        QueueSceneRefresh();
        QueuePatchInstallation();
    }

    private void OnDisable()
    {
        UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
        AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
        _patchInstallRoutine = null;
        _sceneRefreshRoutine = null;
    }

    private void OnDestroy()
    {
        if (_instance == this)
        {
            _instance = null;
        }
    }

    internal static void RequestRefresh()
    {
        if (_instance != null)
        {
            _instance.QueueSceneRefresh();
        }
    }

    internal static void RequestPatchInstall()
    {
        if (_instance != null)
        {
            _instance.QueuePatchInstallation();
        }
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode loadMode)
    {
        // A menu backdrop belongs only to the locker-room scene. Clearing it at
        // the scene boundary avoids the previous 4 Hz ClearMenuPreview polling.
        TlanSydneyAdapter.ClearMenuPreview();
        QueueSceneRefresh();
    }

    private void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
    {
        if (args?.LoadedAssembly == null ||
            !string.Equals(args.LoadedAssembly.GetName().Name, "TLANArena", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Puck loads workshop assemblies from its main mod-manager thread. Wait
        // one frame so TLAN can complete its own Enable routine before patching.
        QueuePatchInstallation();
    }

    private void QueueSceneRefresh()
    {
        if (!isActiveAndEnabled || _sceneRefreshRoutine != null)
        {
            return;
        }

        _sceneRefreshRoutine = StartCoroutine(RefreshCurrentScene());
    }

    private IEnumerator RefreshCurrentScene()
    {
        // Let scene objects and UISettings finish their own Start/enable work
        // before looking them up. This is intentionally event-driven rather
        // than a recurring Update scan.
        yield return null;
        yield return new WaitForEndOfFrame();

        TlanSydneyAdapter.TryAddOplArenaSettingsToggle();
        TlanSydneyAdapter.UpdateMenuPreview();
        _sceneRefreshRoutine = null;
    }

    private void QueuePatchInstallation()
    {
        if (!isActiveAndEnabled
            || _patchInstallRoutine != null
            || TlanSydneyAdapter.PatchInstalled
            || !TlanSydneyAdapter.IsOplArenaEnabled()
            || !TlanSydneyAdapter.IsTlanAssemblyLoaded())
        {
            return;
        }

        _patchInstallRoutine = StartCoroutine(InstallPatchAfterTlanLoads());
    }

    private IEnumerator InstallPatchAfterTlanLoads()
    {
        yield return null;

        if (TlanSydneyAdapter.IsOplArenaEnabled()
            && !TlanSydneyAdapter.PatchInstalled
            && TlanSydneyAdapter.IsTlanAssemblyLoaded()
            && TlanSydneyAdapter.TryInstallPatch())
        {
            QueueSceneRefresh();
        }

        _patchInstallRoutine = null;
    }
}

internal static class TlanSydneyAdapter
{
    private const string HarmonyId = "doma.oplcompanion.opl.arena";
    private const string ArenaBundleTypeName = "TLANArena.Scenery.ArenaBundle";
    private const string ResolverMethodName = "ResolveAssets";

    private static Harmony _harmony;
    private static AssetBundle _sydneyBundle;
    private static GameObject _sydneyPrefab;
    private static PropertyInfo _arenaPrefabProperty;
    private static PropertyInfo _bundleFolderProperty;
    private static PropertyInfo _arenaRootProperty;
    private static SydneyAdapterConfig _adapterConfig;
    private static bool _patchInstalled;
    private static GameObject _menuBackdrop;
    private static bool _menuPreviewAttempted;
    private static readonly List<Renderer> _menuHiddenRenderers = new List<Renderer>();
    private static readonly List<bool> _menuHiddenRendererStates = new List<bool>();
    private static bool _menuRenderSettingsSaved;
    private static Material _menuOriginalSkybox;
    private static Material _menuSkyboxMaterial;
    private static AssetBundle _tlanSkyboxBundle;
    private static bool _settingsToggleAdded;
    private static bool _settingsPatchInstalled;
    private static Color _menuAmbientLight;
    private static float _menuAmbientIntensity;
    private static float _menuReflectionIntensity;
    private static bool _menuFog;
    private static Color _menuFogColor;
    private static float _menuFogDensity;
    private static float _menuFogStartDistance;
    private static float _menuFogEndDistance;
    private static TlanMenuRenderConfig _runtimeLightingConfig;
    private static MethodInfo _tlanEffectiveHours;
    private static MethodInfo _tlanSunHeight;
    private static PropertyInfo _tlanFloodlightsOn;
    private static readonly Dictionary<string, PropertyInfo> _tlanLightingSettings = new Dictionary<string, PropertyInfo>();
    private static bool? _fallbackFloodlightsOn;
    private static bool _legacyThresholdLogged;

    public static bool PatchInstalled => _patchInstalled;

    internal static bool IsTlanAssemblyLoaded()
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            Assembly assembly = assemblies[i];
            if (assembly != null && string.Equals(assembly.GetName().Name, "TLANArena", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static void UpdateMenuPreview()
    {
        bool inLockerRoom = string.Equals(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name, "locker_room", StringComparison.OrdinalIgnoreCase);
        if (!inLockerRoom)
        {
            ClearMenuPreview();
            _menuPreviewAttempted = false;
            return;
        }

        if (_menuBackdrop != null || _menuPreviewAttempted)
        {
            return;
        }

        if (!IsOplArenaEnabled() || !_patchInstalled || !IsTlanEnabledAlongsideThisAdapter())
        {
            ClearMenuPreview();
            _menuPreviewAttempted = false;
            return;
        }

        if (!LoadSydneyPrefab())
        {
            return;
        }

        _menuPreviewAttempted = true;

        try
        {
            TlanMenuRenderConfig menuConfig = LoadTlanMenuRenderConfig();
            Renderer currentMenuIce = FindCurrentMenuIceRenderer();
            HideVanillaMenuArena();
            _menuBackdrop = UnityEngine.Object.Instantiate(_sydneyPrefab);
            _menuBackdrop.name = "SydneyTLANArenaMenuBackdrop";
            _menuBackdrop.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            _menuBackdrop.transform.localScale = Vector3.one;

            DisableMenuPhysics(_menuBackdrop);
            DisableMenuArenaBehaviours(_menuBackdrop);
            DisableMenuShadows(_menuBackdrop);
            _menuBackdrop.AddComponent<SydneyMenuBackdropMarker>();
            ApplyCurrentMenuIceMaterial(_menuBackdrop, currentMenuIce);
            HideMenuSnapshotIce(_menuBackdrop);
            BeforeFloodlightAttach(_menuBackdrop);
            float menuFloodlightIntensity = menuConfig.GetEffectiveFloodlightIntensity(_adapterConfig ?? LoadAdapterConfig());

            SydneyLampGlow[] lampGlows = _menuBackdrop.GetComponentsInChildren<SydneyLampGlow>(true);
            for (int i = 0; i < lampGlows.Length; i++)
            {
                lampGlows[i].ConfigurePreview(
                    (_adapterConfig ?? LoadAdapterConfig()).floodlightEmissionMultiplier,
                    (_adapterConfig ?? LoadAdapterConfig()).floodlightIntensityMax,
                    true,
                    menuFloodlightIntensity,
                    menuConfig.floodlightColorEnabled ? menuConfig.floodlightColor : Color.white);
            }

            DisableEmbeddedSydneySky(_menuBackdrop);
            ApplyOverheadNettingVisibility(_menuBackdrop);
            CaptureMenuRenderSettings();
            ApplyTlanMenuRenderSettings(_menuBackdrop, menuConfig);
            StaticBatchingUtility.Combine(_menuBackdrop);
            Debug.Log("[SydneyTLANArena] Lightweight main-menu stadium snapshot enabled: active TLAN settings, live TRL ice, effective floodlight intensity=" + menuFloodlightIntensity.ToString("0.#") + ".");
        }
        catch (Exception ex)
        {
            Debug.LogError("[SydneyTLANArena] Could not create the conditional main-menu stadium preview: " + ex);
            ClearMenuPreview();
        }
    }

    private static bool IsTlanEnabledAlongsideThisAdapter()
    {
        return _sydneyPrefab != null;
    }

    internal static bool IsOplArenaEnabled()
    {
        _adapterConfig ??= LoadAdapterConfig();
        return _adapterConfig.oplArenaEnabled;
    }

    public static void TryAddOplArenaSettingsToggle()
    {
        if (_settingsToggleAdded)
        {
            return;
        }

        UISettings[] settingsObjects = UnityEngine.Object.FindObjectsByType<UISettings>(FindObjectsSortMode.None);
        for (int i = 0; i < settingsObjects.Length; i++)
        {
            if (TryAddOplArenaSettingsToggle(settingsObjects[i]))
            {
                _settingsToggleAdded = true;
                return;
            }
        }
    }

    private static bool TryAddOplArenaSettingsToggle(object settingsObject)
    {
        if (settingsObject == null)
        {
            return false;
        }

        FieldInfo tabViewField = AccessTools.Field(settingsObject.GetType(), "tabView");
        TabView tabView = tabViewField == null ? null : tabViewField.GetValue(settingsObject) as TabView;
        if (tabView == null)
        {
            return false;
        }

        Tab gameTab = null;
        for (int i = 0; i < tabView.childCount; i++)
        {
            Tab candidate;
            try
            {
                candidate = tabView.GetTab(i);
            }
            catch
            {
                continue;
            }
            if (candidate != null && candidate.label.IndexOf("Game", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                gameTab = candidate;
                break;
            }
        }

        if (gameTab == null || gameTab.contentContainer == null)
        {
            return false;
        }

        VisualElement existingOplToggle = gameTab.Q<VisualElement>("SydneyTLANArenaOplToggle");
        if (existingOplToggle != null)
        {
            VisualElement existingOplRow = FindSettingsRowByLabel(gameTab.contentContainer, "OPL ARENA") ?? existingOplToggle.parent;
            AddOplArenaFieldIlluminationSlider(gameTab, existingOplRow);
            return true;
        }

        VisualElement silhouetteRow = gameTab.Q<VisualElement>("ShowPuckSilhouetteToggle");
        Toggle silhouetteToggle = silhouetteRow as Toggle ?? silhouetteRow?.Q<Toggle>();

        VisualElement rowParent = silhouetteRow == null ? null : silhouetteRow.parent;
        if (silhouetteToggle != null && rowParent != null)
        {
            Toggle nativeOplToggle = new Toggle("OPL ARENA")
            {
                name = "SydneyTLANArenaOplToggle",
                value = IsOplArenaEnabled()
            };
            CopyClassList(silhouetteToggle, nativeOplToggle);
            nativeOplToggle.RegisterValueChangedCallback(change => SetOplArenaEnabled(change.newValue));

            VisualElement oplRow = nativeOplToggle;
            if (!ReferenceEquals(silhouetteRow, silhouetteToggle))
            {
                oplRow = new VisualElement
                {
                    name = "SydneyTLANArenaOplToggleRow"
                };
                CopyClassList(silhouetteRow, oplRow);
                oplRow.Add(nativeOplToggle);
            }

            rowParent.Insert(rowParent.IndexOf(silhouetteRow), oplRow);
            AddOplArenaFieldIlluminationSlider(gameTab, oplRow);
            Debug.Log("[SydneyTLANArena] Added OPL ARENA as its own native Game settings row.");
            return true;
        }

        if (gameTab.contentContainer.Q<VisualElement>("SydneyTLANArenaOplToggleRow") != null)
        {
            return true;
        }

        VisualElement row = new VisualElement
        {
            name = "SydneyTLANArenaOplToggleRow"
        };
        row.style.flexDirection = FlexDirection.Row;
        row.style.justifyContent = Justify.SpaceBetween;
        row.style.alignItems = Align.Center;
        row.style.minHeight = 54f;
        row.style.paddingLeft = 18f;
        row.style.paddingRight = 18f;
        row.style.marginBottom = 6f;

        VisualElement textColumn = new VisualElement();
        textColumn.style.flexGrow = 1f;
        Label title = new Label("OPL ARENA");
        title.style.fontSize = 16f;
        Label description = new Label("Sydney arena and OPL lighting effects");
        description.style.fontSize = 12f;
        description.style.color = new StyleColor(new Color(0.62f, 0.62f, 0.62f, 1f));
        textColumn.Add(title);
        textColumn.Add(description);

        Toggle fallbackToggle = new Toggle
        {
            name = "SydneyTLANArenaOplToggle",
            value = IsOplArenaEnabled()
        };
        fallbackToggle.RegisterValueChangedCallback(change => SetOplArenaEnabled(change.newValue));
        row.Add(textColumn);
        row.Add(fallbackToggle);
        VisualElement fallbackSilhouetteRow = FindSettingsRowByLabel(gameTab.contentContainer, "Show Puck Silhouette");
        int insertIndex = 0;
        if (fallbackSilhouetteRow != null)
        {
            for (int i = 0; i < gameTab.contentContainer.childCount; i++)
            {
                if (ReferenceEquals(gameTab.contentContainer.ElementAt(i), fallbackSilhouetteRow))
                {
                    insertIndex = i;
                    break;
                }
            }
        }

        gameTab.contentContainer.Insert(insertIndex, row);
        AddOplArenaFieldIlluminationSlider(gameTab, row);
        Debug.Log("[SydneyTLANArena] Added OPL ARENA toggle to Settings > Game.");
        return true;
    }

    private static void AddOplArenaFieldIlluminationSlider(Tab gameTab, VisualElement anchorRow)
    {
        if (gameTab == null || gameTab.contentContainer == null)
        {
            return;
        }

        VisualElement existingFieldRow = gameTab.Q<VisualElement>("SydneyTLANArenaFieldIlluminationRow");
        if (existingFieldRow != null)
        {
            AddOplArenaGoalLightSlider(gameTab, existingFieldRow);
            return;
        }

        VisualElement row = new VisualElement
        {
            name = "SydneyTLANArenaFieldIlluminationRow"
        };
        if (anchorRow != null)
        {
            CopyClassList(anchorRow, row);
        }
        row.style.flexDirection = FlexDirection.Row;
        row.style.justifyContent = Justify.SpaceBetween;
        row.style.alignItems = Align.Center;
        row.style.minHeight = 54f;
        row.style.paddingLeft = 18f;
        row.style.paddingRight = 18f;
        row.style.marginBottom = 6f;

        VisualElement textColumn = new VisualElement
        {
            style =
            {
                flexGrow = 1f
            }
        };
        Label title = new Label("FLOODLIGHT FIELD ILLUMINATION");
        title.style.fontSize = 16f;
        Label description = new Label("Adjusts floodlight illumination across the ice and rink boards");
        description.style.fontSize = 12f;
        description.style.color = new StyleColor(new Color(0.62f, 0.62f, 0.62f, 1f));
        textColumn.Add(title);
        textColumn.Add(description);

        Slider slider = new Slider
        {
            name = "SydneyTLANArenaFieldIlluminationSlider",
            lowValue = 0f,
            highValue = 20f,
            value = GetFieldIlluminationMultiplier(),
            direction = SliderDirection.Horizontal,
            showInputField = true
        };
        slider.style.flexGrow = 1f;
        slider.style.minWidth = 250f;
        slider.style.maxWidth = 390f;
        slider.style.marginLeft = 18f;
        slider.RegisterCallback<AttachToPanelEvent>(_ => StyleOplArenaSlider(slider));
        slider.RegisterValueChangedCallback(change =>
        {
            float value = Mathf.Clamp(change.newValue, 0f, 20f);
            slider.SetValueWithoutNotify(value);
            SetFieldIlluminationMultiplier(value);
        });

        row.Add(textColumn);
        row.Add(slider);

        VisualElement parent = anchorRow?.parent ?? gameTab.contentContainer;
        int insertIndex = parent.IndexOf(anchorRow);
        if (insertIndex < 0)
        {
            insertIndex = parent.childCount - 1;
        }
        parent.Insert(Mathf.Clamp(insertIndex + 1, 0, parent.childCount), row);
        AddOplArenaGoalLightSlider(gameTab, row);
    }

    private static void AddOplArenaGoalLightSlider(Tab gameTab, VisualElement anchorRow)
    {
        if (gameTab == null || gameTab.contentContainer == null)
        {
            return;
        }

        VisualElement existingGoalRow = gameTab.Q<VisualElement>("SydneyTLANArenaGoalLightIntensityRow");
        if (existingGoalRow != null)
        {
            AddOplArenaGoalHousingGlowSlider(gameTab, existingGoalRow);
            return;
        }

        VisualElement row = new VisualElement
        {
            name = "SydneyTLANArenaGoalLightIntensityRow"
        };
        if (anchorRow != null)
        {
            CopyClassList(anchorRow, row);
        }
        row.style.flexDirection = FlexDirection.Row;
        row.style.justifyContent = Justify.SpaceBetween;
        row.style.alignItems = Align.Center;
        row.style.minHeight = 54f;
        row.style.paddingLeft = 18f;
        row.style.paddingRight = 18f;
        row.style.marginBottom = 6f;

        VisualElement textColumn = new VisualElement
        {
            style =
            {
                flexGrow = 1f
            }
        };
        Label title = new Label("GOAL SIREN BEAM INTENSITY");
        title.style.fontSize = 16f;
        Label description = new Label("Adjusts the red beams and their illumination of surfaces");
        description.style.fontSize = 12f;
        description.style.color = new StyleColor(new Color(0.62f, 0.62f, 0.62f, 1f));
        textColumn.Add(title);
        textColumn.Add(description);

        Slider slider = new Slider
        {
            name = "SydneyTLANArenaGoalLightIntensitySlider",
            lowValue = SydneyAdapterConfig.MinSirenIntensity,
            highValue = SydneyAdapterConfig.MaxSirenIntensity,
            value = GetGoalSirenIntensityMultiplier(),
            direction = SliderDirection.Horizontal,
            showInputField = true
        };
        slider.style.flexGrow = 1f;
        slider.style.minWidth = 250f;
        slider.style.maxWidth = 390f;
        slider.style.marginLeft = 18f;
        slider.RegisterCallback<AttachToPanelEvent>(_ => StyleOplArenaSlider(slider));
        slider.RegisterValueChangedCallback(change =>
        {
            float value = Mathf.Clamp(change.newValue, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
            slider.SetValueWithoutNotify(value);
            SetGoalSirenIntensityMultiplier(value);
        });

        row.Add(textColumn);
        row.Add(slider);

        VisualElement parent = anchorRow?.parent ?? gameTab.contentContainer;
        int insertIndex = parent.IndexOf(anchorRow);
        if (insertIndex < 0)
        {
            insertIndex = parent.childCount - 1;
        }
        parent.Insert(Mathf.Clamp(insertIndex + 1, 0, parent.childCount), row);
        AddOplArenaGoalHousingGlowSlider(gameTab, row);
    }

    private static void AddOplArenaGoalHousingGlowSlider(Tab gameTab, VisualElement anchorRow)
    {
        if (gameTab == null || gameTab.contentContainer == null ||
            gameTab.Q<VisualElement>("SydneyTLANArenaGoalHousingGlowRow") != null)
        {
            return;
        }

        VisualElement row = new VisualElement
        {
            name = "SydneyTLANArenaGoalHousingGlowRow"
        };
        if (anchorRow != null)
        {
            CopyClassList(anchorRow, row);
        }
        row.style.flexDirection = FlexDirection.Row;
        row.style.justifyContent = Justify.SpaceBetween;
        row.style.alignItems = Align.Center;
        row.style.minHeight = 54f;
        row.style.paddingLeft = 18f;
        row.style.paddingRight = 18f;
        row.style.marginBottom = 6f;

        VisualElement textColumn = new VisualElement
        {
            style =
            {
                flexGrow = 1f
            }
        };
        Label title = new Label("GOAL SIREN HOUSING GLOW");
        title.style.fontSize = 16f;
        Label description = new Label("Adjusts red housing and bulb glow; glass opacity stays constant");
        description.style.fontSize = 12f;
        description.style.color = new StyleColor(new Color(0.62f, 0.62f, 0.62f, 1f));
        textColumn.Add(title);
        textColumn.Add(description);

        Slider slider = new Slider
        {
            name = "SydneyTLANArenaGoalHousingGlowSlider",
            lowValue = SydneyAdapterConfig.MinSirenIntensity,
            highValue = SydneyAdapterConfig.MaxSirenIntensity,
            value = GetGoalSirenHousingGlowMultiplier(),
            direction = SliderDirection.Horizontal,
            showInputField = true
        };
        slider.style.flexGrow = 1f;
        slider.style.minWidth = 250f;
        slider.style.maxWidth = 390f;
        slider.style.marginLeft = 18f;
        slider.RegisterCallback<AttachToPanelEvent>(_ => StyleOplArenaSlider(slider));
        slider.RegisterValueChangedCallback(change =>
        {
            float value = Mathf.Clamp(change.newValue, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
            slider.SetValueWithoutNotify(value);
            SetGoalSirenHousingGlowMultiplier(value);
        });

        row.Add(textColumn);
        row.Add(slider);

        VisualElement parent = anchorRow?.parent ?? gameTab.contentContainer;
        int insertIndex = parent.IndexOf(anchorRow);
        if (insertIndex < 0)
        {
            insertIndex = parent.childCount - 1;
        }
        parent.Insert(Mathf.Clamp(insertIndex + 1, 0, parent.childCount), row);
    }

    private static void StyleOplArenaSlider(Slider slider)
    {
        slider.style.fontSize = 12f;
        slider.style.overflow = Overflow.Hidden;
        VisualElement tracker = slider.Q<VisualElement>(className: "unity-base-slider__tracker");
        if (tracker != null)
        {
            tracker.style.backgroundColor = new StyleColor(new Color(0.18f, 0.18f, 0.18f, 1f));
        }
    }

    private static float GetFieldIlluminationMultiplier()
    {
        _adapterConfig ??= LoadAdapterConfig();
        return Mathf.Clamp(_adapterConfig.floodlightFieldIlluminationMultiplier, 0f, 20f);
    }

    private static float GetGoalSirenIntensityMultiplier()
    {
        _adapterConfig ??= LoadAdapterConfig();
        return Mathf.Clamp(_adapterConfig.goalSirenIntensityMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
    }

    private static void SetGoalSirenIntensityMultiplier(float multiplier)
    {
        _adapterConfig ??= LoadAdapterConfig();
        float clamped = Mathf.Clamp(multiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
        if (Mathf.Abs(_adapterConfig.goalSirenIntensityMultiplier - clamped) < 0.001f)
        {
            return;
        }

        _adapterConfig.goalSirenIntensityMultiplier = clamped;
        SaveAdapterConfig(_adapterConfig);

        SydneyGoalSirenController[] controllers = UnityEngine.Object.FindObjectsByType<SydneyGoalSirenController>(FindObjectsSortMode.None);
        for (int i = 0; i < controllers.Length; i++)
        {
            if (controllers[i] != null)
            {
                controllers[i].SetBeamIntensityMultiplier(clamped);
            }
        }

        Debug.Log("[SydneyTLANArena] Red goal siren beam intensity multiplier set to " + clamped.ToString("0.##") + "x.");
    }

    private static float GetGoalSirenHousingGlowMultiplier()
    {
        _adapterConfig ??= LoadAdapterConfig();
        return Mathf.Clamp(_adapterConfig.goalSirenHousingGlowMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
    }

    private static void SetGoalSirenHousingGlowMultiplier(float multiplier)
    {
        _adapterConfig ??= LoadAdapterConfig();
        float clamped = Mathf.Clamp(multiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
        if (Mathf.Abs(_adapterConfig.goalSirenHousingGlowMultiplier - clamped) < 0.001f)
        {
            return;
        }

        _adapterConfig.goalSirenHousingGlowMultiplier = clamped;
        SaveAdapterConfig(_adapterConfig);

        SydneyGoalSirenController[] controllers = UnityEngine.Object.FindObjectsByType<SydneyGoalSirenController>(FindObjectsSortMode.None);
        for (int i = 0; i < controllers.Length; i++)
        {
            if (controllers[i] != null)
            {
                controllers[i].SetHousingGlowMultiplier(clamped);
            }
        }

        Debug.Log("[SydneyTLANArena] Goal siren housing glow multiplier set to " + clamped.ToString("0.##") + "x.");
    }

    private static VisualElement FindSettingsRowByLabel(VisualElement root, string labelText)
    {
        Label label = FindLabel(root, labelText);
        if (label == null)
        {
            return null;
        }

        VisualElement row = label;
        while (row.parent != null && !ReferenceEquals(row.parent, root))
        {
            row = row.parent;
        }

        return ReferenceEquals(row.parent, root) ? row : null;
    }

    private static void CopyClassList(VisualElement source, VisualElement destination)
    {
        if (source == null || destination == null)
        {
            return;
        }

        foreach (string className in source.GetClasses())
        {
            destination.AddToClassList(className);
        }
    }

    private static Label FindLabel(VisualElement root, string labelText)
    {
        if (root is Label label && label.text.IndexOf(labelText, StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return label;
        }

        for (int i = 0; i < root.childCount; i++)
        {
            Label result = FindLabel(root.ElementAt(i), labelText);
            if (result != null)
            {
                return result;
            }
        }

        return null;
    }

    private static void AfterSettingsInitialized(object __instance)
    {
        if (TryAddOplArenaSettingsToggle(__instance))
        {
            _settingsToggleAdded = true;
        }
    }

    private static void SetOplArenaEnabled(bool enabled)
    {
        _adapterConfig ??= LoadAdapterConfig();
        if (_adapterConfig.oplArenaEnabled == enabled)
        {
            return;
        }

        _adapterConfig.oplArenaEnabled = enabled;
        SaveAdapterConfig(_adapterConfig);
        AddOplArenaChangeChatMessage();
        ClearMenuPreview();
        _menuPreviewAttempted = false;

        if (enabled)
        {
            if (_patchInstalled)
            {
                ApplySydneyAssets();
                RefreshTlanArenaAssets();
            }
            else
            {
                if (TryInstallPatch())
                {
                    RefreshTlanArenaAssets();
                }
            }
            Debug.Log("[SydneyTLANArena] OPL ARENA enabled. TLAN arena assets were refreshed for the next/current arena load.");
            TlanSydneyBootstrap.RequestPatchInstall();
        }
        else
        {
            RestoreTlanAssetsAfterDisable();
            Debug.Log("[SydneyTLANArena] OPL ARENA disabled. TLAN standard arena assets were restored for the next/current arena load.");
        }

        // Settings changes are one of the few times a locker-room preview needs
        // refreshing. Schedule that single refresh instead of relying on Update.
        TlanSydneyBootstrap.RequestRefresh();
    }

    private static void SetFieldIlluminationMultiplier(float multiplier)
    {
        _adapterConfig ??= LoadAdapterConfig();
        float clamped = Mathf.Clamp(multiplier, 0f, 20f);
        if (Mathf.Abs(_adapterConfig.floodlightFieldIlluminationMultiplier - clamped) < 0.001f)
        {
            return;
        }

        _adapterConfig.floodlightFieldIlluminationMultiplier = clamped;
        SaveAdapterConfig(_adapterConfig);

        SydneyFloodlightFieldIllumination[] controllers = UnityEngine.Object.FindObjectsByType<SydneyFloodlightFieldIllumination>(FindObjectsSortMode.None);
        for (int i = 0; i < controllers.Length; i++)
        {
            if (controllers[i] != null)
            {
                controllers[i].SetMultiplier(clamped);
            }
        }

        Debug.Log("[SydneyTLANArena] Floodlight field illumination multiplier set to " + clamped.ToString("0.##") + "x.");
    }

    private static void AddOplArenaChangeChatMessage()
    {
        EventManager.Trigger(new ChatMessageReceived(ChatMessage.CreateSystem("Changes will be reflected next time you enter a server")));
    }

    private static void RestoreTlanAssetsAfterDisable()
    {
        RefreshTlanArenaAssets();
    }

    private static void RefreshTlanArenaAssets()
    {
        if (!_patchInstalled)
        {
            return;
        }

        try
        {
            Type arenaBundleType = AccessTools.TypeByName(ArenaBundleTypeName);
            MethodInfo resolver = arenaBundleType == null
                ? null
                : AccessTools.Method(arenaBundleType, ResolverMethodName, Type.EmptyTypes);
            if (resolver == null)
            {
                return;
            }

            resolver.Invoke(null, null);
        }
        catch (Exception ex)
        {
            Exception detail = ex is TargetInvocationException && ex.InnerException != null
                ? ex.InnerException
                : ex;
            Debug.LogWarning("[SydneyTLANArena] Could not refresh TLAN arena assets after changing OPL ARENA: " + detail);
        }
    }

    private static void HideVanillaMenuArena()
    {
        LockerRoomPlayer[] players = UnityEngine.Object.FindObjectsByType<LockerRoomPlayer>(FindObjectsSortMode.None);
        LockerRoomStick[] sticks = UnityEngine.Object.FindObjectsByType<LockerRoomStick>(FindObjectsSortMode.None);
        Renderer[] renderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
        for (int i = 0; i < renderers.Length; i++)
        {
            Renderer renderer = renderers[i];
            // PanelRenderer is itself a Unity Renderer and draws Puck's entire
            // UI Toolkit panel, including the main-menu buttons. It must stay
            // enabled while the arena backdrop is being swapped.
            if (renderer == null || renderer is PanelRenderer || IsMenuPlayerRenderer(renderer, players, sticks) || IsMenuIceRenderer(renderer))
            {
                continue;
            }

            _menuHiddenRenderers.Add(renderer);
            _menuHiddenRendererStates.Add(renderer.enabled);
            renderer.enabled = false;
        }
    }

    private static bool IsMenuPlayerRenderer(Renderer renderer, LockerRoomPlayer[] players, LockerRoomStick[] sticks)
    {
        for (int i = 0; i < players.Length; i++)
        {
            if (players[i] != null && renderer.transform.IsChildOf(players[i].transform))
            {
                return true;
            }
        }
        for (int i = 0; i < sticks.Length; i++)
        {
            if (sticks[i] != null && renderer.transform.IsChildOf(sticks[i].transform))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsMenuIceRenderer(Renderer renderer)
    {
        string objectName = renderer.gameObject.name;
        return string.Equals(objectName, "Ice Bottom", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(objectName, "Ice Top", StringComparison.OrdinalIgnoreCase);
    }

    private static void HideMenuSnapshotIce(GameObject root)
    {
        Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
        int hidden = 0;
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] != null && (IsMenuIceRenderer(renderers[i]) || LooksLikeIce(renderers[i])))
            {
                renderers[i].enabled = false;
                hidden++;
            }
        }
        Debug.Log("[SydneyTLANArena] Menu snapshot is using the locker-room/TRL ice renderer; hid " + hidden + " duplicate Sydney ice renderer(s).");
    }

    private static void DisableMenuPhysics(GameObject root)
    {
        Collider[] colliders = root.GetComponentsInChildren<Collider>(true);
        for (int i = 0; i < colliders.Length; i++)
        {
            if (colliders[i] != null)
            {
                colliders[i].enabled = false;
            }
        }

        Rigidbody[] rigidbodies = root.GetComponentsInChildren<Rigidbody>(true);
        for (int i = 0; i < rigidbodies.Length; i++)
        {
            if (rigidbodies[i] != null)
            {
                rigidbodies[i].isKinematic = true;
                rigidbodies[i].detectCollisions = false;
            }
        }
    }

    private static void DisableMenuArenaBehaviours(GameObject root)
    {
        MonoBehaviour[] behaviours = root.GetComponentsInChildren<MonoBehaviour>(true);
        for (int i = 0; i < behaviours.Length; i++)
        {
            if (behaviours[i] != null)
            {
                behaviours[i].enabled = false;
            }
        }
    }

    private static void DisableMenuShadows(GameObject root)
    {
        Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] == null)
            {
                continue;
            }

            renderers[i].shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderers[i].receiveShadows = false;
        }
    }

    private static Renderer FindCurrentMenuIceRenderer()
    {
        Renderer source = FindSceneRenderer("Ice Bottom");
        if (source != null)
        {
            return source;
        }

        Renderer[] sceneRenderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
        for (int i = 0; i < sceneRenderers.Length; i++)
        {
            if (sceneRenderers[i] != null && LooksLikeIce(sceneRenderers[i]))
            {
                return sceneRenderers[i];
            }
        }
        return null;
    }

    private static void ApplyCurrentMenuIceMaterial(GameObject root, Renderer sourceIceBottom)
    {
        if (sourceIceBottom == null)
        {
            Debug.LogWarning("[SydneyTLANArena] Could not find the current locker-room ice material to copy into the menu snapshot.");
            return;
        }

        Renderer[] targetRenderers = root.GetComponentsInChildren<Renderer>(true);
        int copied = 0;
        for (int i = 0; i < targetRenderers.Length; i++)
        {
            if (targetRenderers[i] != null && LooksLikeIce(targetRenderers[i]))
            {
                CopyIceMaterial(sourceIceBottom, targetRenderers[i]);
                copied++;
            }
        }

        Renderer sourceIceTop = FindSceneRenderer("Ice Top");
        Renderer targetIceTop = FindRenderer(root, "Ice Top");
        if (sourceIceTop != null && targetIceTop != null)
        {
            CopyIceMaterial(sourceIceTop, targetIceTop);
        }

        Debug.Log("[SydneyTLANArena] Copied the active TRL/locker-room ice material to " + copied + " menu snapshot renderer(s).");
    }

    private static Renderer FindSceneRenderer(string objectName)
    {
        Renderer[] renderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] != null && string.Equals(renderers[i].gameObject.name, objectName, StringComparison.OrdinalIgnoreCase))
            {
                return renderers[i];
            }
        }
        return null;
    }

    private static void CopyIceMaterial(Renderer source, Renderer target)
    {
        Material sourceMaterial = source.material;
        Material targetMaterial = target.material;
        if (sourceMaterial == null || targetMaterial == null)
        {
            return;
        }

        string[] textureProperties = { "_BaseMap", "baseColorTexture", "_MainTex" };
        for (int i = 0; i < textureProperties.Length; i++)
        {
            if (sourceMaterial.HasProperty(textureProperties[i]) && targetMaterial.HasProperty(textureProperties[i]))
            {
                Texture texture = sourceMaterial.GetTexture(textureProperties[i]);
                if (texture != null)
                {
                    targetMaterial.SetTexture(textureProperties[i], texture);
                }
            }
        }

        string[] colorProperties = { "_BaseColor", "_Color" };
        for (int i = 0; i < colorProperties.Length; i++)
        {
            if (sourceMaterial.HasProperty(colorProperties[i]) && targetMaterial.HasProperty(colorProperties[i]))
            {
                targetMaterial.SetColor(colorProperties[i], sourceMaterial.GetColor(colorProperties[i]));
            }
        }

        if (sourceMaterial.HasProperty("_Smoothness") && targetMaterial.HasProperty("_Smoothness"))
        {
            targetMaterial.SetFloat("_Smoothness", sourceMaterial.GetFloat("_Smoothness"));
        }
    }

    private static void DisableEmbeddedSydneySky(GameObject root)
    {
        Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] != null && IsSydneySkyRenderer(renderers[i]))
            {
                renderers[i].enabled = false;
            }
        }
    }

    private static void CaptureMenuRenderSettings()
    {
        if (!_menuRenderSettingsSaved)
        {
            _menuAmbientLight = RenderSettings.ambientLight;
            _menuAmbientIntensity = RenderSettings.ambientIntensity;
            _menuReflectionIntensity = RenderSettings.reflectionIntensity;
            _menuFog = RenderSettings.fog;
            _menuFogColor = RenderSettings.fogColor;
            _menuFogDensity = RenderSettings.fogDensity;
            _menuFogStartDistance = RenderSettings.fogStartDistance;
            _menuFogEndDistance = RenderSettings.fogEndDistance;
            _menuOriginalSkybox = RenderSettings.skybox;
            _menuRenderSettingsSaved = true;
        }
    }

    private static void ApplyTlanMenuRenderSettings(GameObject root, TlanMenuRenderConfig config)
    {
        if (config == null)
        {
            return;
        }

        float nightFactor = config.GetNightFactor();
        RenderSettings.fog = config.fogEnabled;
        RenderSettings.fogColor = Color.Lerp(config.fogDayColor, config.fogNightColor, nightFactor);
        RenderSettings.fogStartDistance = Mathf.Lerp(config.fogDayStart, config.fogNightStart, nightFactor);
        RenderSettings.fogEndDistance = Mathf.Lerp(config.fogDayEnd, config.fogNightEnd, nightFactor);
        ApplyTlanMenuSkybox(config);

        bool hasActiveDirectional = false;
        Light[] sceneLights = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
        for (int i = 0; i < sceneLights.Length; i++)
        {
            if (sceneLights[i] != null && sceneLights[i].enabled && sceneLights[i].type == LightType.Directional)
            {
                hasActiveDirectional = true;
                break;
            }
        }

        if (!hasActiveDirectional && root != null)
        {
            float dayFactor = 1f - nightFactor;
            GameObject sunObject = new GameObject("SydneyTLANArenaMenuSun");
            sunObject.transform.SetParent(root.transform, false);
            sunObject.transform.rotation = Quaternion.Euler(90f - Mathf.Lerp(-25f, 65f, dayFactor), 25f, 0f);
            Light sun = sunObject.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.color = Color.Lerp(new Color(0.22f, 0.3f, 0.5f, 1f), Color.white, dayFactor);
            sun.intensity = Mathf.Lerp(0.08f, 1f, dayFactor) * config.sunIntensityScale;
            sun.shadows = LightShadows.None;
            sun.cullingMask = ~0;
            sun.renderingLayerMask = -1;
        }

        ApplyTlanMenuPostProcessing(root, config);

        // TLAN's active volume remains in control when one already exists. A
        // small fallback volume is created only for a direct locker-room boot.
        Debug.Log("[SydneyTLANArena] Applied active TLAN locker-room render profile: time=" +
                  config.manualHour.ToString("0.##") + ", nightFactor=" + nightFactor.ToString("0.##") +
                  ", bloom=" + config.bloomIntensity.ToString("0.##") + ", TRL ice renderer retained.");
    }

    private static void ApplyTlanMenuPostProcessing(GameObject root, TlanMenuRenderConfig config)
    {
        Type volumeType = Type.GetType("UnityEngine.Rendering.Volume, Unity.RenderPipelines.Core.Runtime");
        Type volumeProfileType = Type.GetType("UnityEngine.Rendering.VolumeProfile, Unity.RenderPipelines.Core.Runtime");
        if (volumeType == null || volumeProfileType == null)
        {
            return;
        }

        UnityEngine.Object[] existingVolumes = Resources.FindObjectsOfTypeAll(volumeType);
        for (int i = 0; i < existingVolumes.Length; i++)
        {
            Component existingVolume = existingVolumes[i] as Component;
            if (existingVolume != null && existingVolume.gameObject != root && existingVolume.gameObject.activeInHierarchy &&
                existingVolume.gameObject.scene.name == UnityEngine.SceneManagement.SceneManager.GetActiveScene().name)
            {
                return;
            }
        }

        Type bloomType = Type.GetType("UnityEngine.Rendering.Universal.Bloom, Unity.RenderPipelines.Universal.Runtime");
        Type tonemappingType = Type.GetType("UnityEngine.Rendering.Universal.Tonemapping, Unity.RenderPipelines.Universal.Runtime");
        if (bloomType == null && tonemappingType == null)
        {
            return;
        }

        GameObject volumeObject = new GameObject("SydneyTLANArenaMenuPostProcessing");
        volumeObject.transform.SetParent(root.transform, false);
        Component volume = volumeObject.AddComponent(volumeType);
        SetMember(volume, "isGlobal", true);
        SetMember(volume, "priority", 1000f);

        ScriptableObject profile = ScriptableObject.CreateInstance(volumeProfileType);
        profile.name = "Sydney TLAN Menu Render Profile (Runtime)";
        SetMember(volume, "sharedProfile", profile);

        if (bloomType != null && config.bloomEnabled)
        {
            object bloom = AddVolumeOverride(profile, bloomType);
            SetVolumeParameter(bloom, "threshold", config.bloomThreshold);
            SetVolumeParameter(bloom, "intensity", config.bloomIntensity);
            SetVolumeParameter(bloom, "scatter", config.bloomScatter);
        }

        if (tonemappingType != null)
        {
            object tonemapping = AddVolumeOverride(profile, tonemappingType);
            Type modeType = GetValueType(tonemapping, "mode");
            if (modeType != null)
            {
                try
                {
                    SetVolumeParameter(tonemapping, "mode", Enum.Parse(modeType, string.IsNullOrEmpty(config.toneMapping) ? "Neutral" : config.toneMapping, true));
                }
                catch
                {
                    SetVolumeParameter(tonemapping, "mode", Enum.Parse(modeType, "Neutral", true));
                }
            }
            SetVolumeParameter(tonemapping, "postExposure", config.toneMappingExposure);
            SetVolumeParameter(tonemapping, "contrast", config.toneMappingContrast);
        }

        SydneyMenuPostProcessingMarker marker = volumeObject.AddComponent<SydneyMenuPostProcessingMarker>();
        marker.Initialize(profile);
    }

    private static void ApplyTlanMenuSkybox(TlanMenuRenderConfig config)
    {
        Material currentSkybox = RenderSettings.skybox;
        if (currentSkybox != null && currentSkybox.name.IndexOf("TLANskybox", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            _menuSkyboxMaterial = UnityEngine.Object.Instantiate(currentSkybox);
            _menuSkyboxMaterial.name = "TLANskybox Menu Preview (Runtime)";
            ApplySkyboxProfile(_menuSkyboxMaterial, config);
            RenderSettings.skybox = _menuSkyboxMaterial;
            DynamicGI.UpdateEnvironment();
            Debug.Log("[SydneyTLANArena] The active TLAN skybox was already present in locker_room; cloned it for the menu time profile.");
            return;
        }

        string bundlePath = GetTlanSkyboxBundlePath();
        if (string.IsNullOrEmpty(bundlePath) || !File.Exists(bundlePath))
        {
            Debug.LogWarning("[SydneyTLANArena] TLAN skybox bundle was not found; locker_room will retain its existing skybox.");
            return;
        }

        try
        {
            _tlanSkyboxBundle = AssetBundle.LoadFromFile(bundlePath);
            if (_tlanSkyboxBundle == null)
            {
                Debug.LogWarning("[SydneyTLANArena] Unity could not load the TLAN skybox bundle for the locker-room preview.");
                return;
            }

            string materialPath = null;
            string[] assetNames = _tlanSkyboxBundle.GetAllAssetNames();
            for (int i = 0; i < assetNames.Length; i++)
            {
                if (assetNames[i].EndsWith("tlanskybox.mat", StringComparison.OrdinalIgnoreCase))
                {
                    materialPath = assetNames[i];
                    break;
                }
            }

            if (materialPath == null)
            {
                Debug.LogWarning("[SydneyTLANArena] TLAN skybox bundle did not contain a TLANskybox material.");
                UnloadTlanSkyboxBundle();
                return;
            }

            Material sourceMaterial = _tlanSkyboxBundle.LoadAsset<Material>(materialPath);
            if (sourceMaterial == null)
            {
                Debug.LogWarning("[SydneyTLANArena] TLANskybox material could not be loaded from the workshop bundle.");
                UnloadTlanSkyboxBundle();
                return;
            }

            _menuSkyboxMaterial = UnityEngine.Object.Instantiate(sourceMaterial);
            _menuSkyboxMaterial.name = "TLANskybox Menu Preview (Runtime)";
            ApplySkyboxProfile(_menuSkyboxMaterial, config);
            RenderSettings.skybox = _menuSkyboxMaterial;
            DynamicGI.UpdateEnvironment();
            Debug.Log("[SydneyTLANArena] Loaded the TLAN skybox directly for the locker-room preview at " + bundlePath + ".");
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SydneyTLANArena] Could not apply the TLAN skybox to locker_room: " + ex.Message);
            if (_menuSkyboxMaterial != null)
            {
                UnityEngine.Object.Destroy(_menuSkyboxMaterial);
                _menuSkyboxMaterial = null;
            }
            UnloadTlanSkyboxBundle();
        }
    }

    private static void ApplySkyboxProfile(Material material, TlanMenuRenderConfig config)
    {
        if (material == null || config == null)
        {
            return;
        }

        if (material.HasProperty("_Transition"))
        {
            material.SetFloat("_Transition", Mathf.Lerp(0f, 1f, config.GetNightFactor()));
        }

        if (material.HasProperty("_SunDirection"))
        {
            float dayFactor = 1f - config.GetNightFactor();
            Quaternion rotation = Quaternion.Euler(90f - Mathf.Lerp(-25f, 65f, dayFactor), 25f, 0f);
            Vector3 direction = rotation * Vector3.forward;
            material.SetVector("_SunDirection", new Vector4(direction.x, direction.y, direction.z, 0f));
        }
    }

    private static string GetTlanSkyboxBundlePath()
    {
        var mod = ModManager.GetModById("3739199569");
        if (mod == null || string.IsNullOrEmpty(mod.ContentPath))
            return null;

        return Path.Combine(mod.ContentPath, "AssetBundles", "tlanskybox");
    }

    private static void UnloadTlanSkyboxBundle()
    {
        if (_tlanSkyboxBundle != null)
        {
            _tlanSkyboxBundle.Unload(false);
            _tlanSkyboxBundle = null;
        }
    }

    private static object AddVolumeOverride(ScriptableObject profile, Type overrideType)
    {
        MethodInfo[] methods = profile.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo method = methods[i];
            if (method.Name != "Add" || !method.IsGenericMethodDefinition || method.GetGenericArguments().Length != 1)
            {
                continue;
            }

            ParameterInfo[] parameters = method.GetParameters();
            object[] arguments = parameters.Length == 0 ? null : new object[parameters.Length];
            for (int parameterIndex = 0; parameterIndex < parameters.Length; parameterIndex++)
            {
                arguments[parameterIndex] = parameterIndex == 0 && parameters[parameterIndex].ParameterType == typeof(bool);
            }

            try
            {
                return method.MakeGenericMethod(overrideType).Invoke(profile, arguments);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    private static void SetVolumeParameter(object component, string memberName, object value)
    {
        if (component == null)
        {
            return;
        }

        object parameter = GetMember(component, memberName);
        if (parameter == null)
        {
            return;
        }

        SetMember(parameter, "overrideState", true);
        SetMember(parameter, "value", value);
    }

    private static Type GetValueType(object component, string memberName)
    {
        object parameter = GetMember(component, memberName);
        if (parameter == null)
        {
            return null;
        }

        PropertyInfo valueProperty = parameter.GetType().GetProperty("value", BindingFlags.Instance | BindingFlags.Public);
        return valueProperty == null ? null : valueProperty.PropertyType;
    }

    private static object GetMember(object target, string memberName)
    {
        if (target == null)
        {
            return null;
        }

        Type type = target.GetType();
        PropertyInfo property = type.GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public);
        if (property != null && property.CanRead)
        {
            return property.GetValue(target, null);
        }

        FieldInfo field = type.GetField(memberName, BindingFlags.Instance | BindingFlags.Public);
        return field == null ? null : field.GetValue(target);
    }

    private static void SetMember(object target, string memberName, object value)
    {
        if (target == null)
        {
            return;
        }

        Type type = target.GetType();
        PropertyInfo property = type.GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public);
        if (property != null && property.CanWrite)
        {
            try
            {
                property.SetValue(target, value, null);
            }
            catch
            {
            }
            return;
        }

        FieldInfo field = type.GetField(memberName, BindingFlags.Instance | BindingFlags.Public);
        if (field != null)
        {
            try
            {
                field.SetValue(target, value);
            }
            catch
            {
            }
        }
    }

    public static void ClearMenuPreview()
    {
        if (_menuBackdrop != null)
        {
            UnityEngine.Object.Destroy(_menuBackdrop);
            _menuBackdrop = null;
        }

        for (int i = 0; i < _menuHiddenRenderers.Count; i++)
        {
            if (_menuHiddenRenderers[i] != null)
            {
                _menuHiddenRenderers[i].enabled = _menuHiddenRendererStates[i];
            }
        }
        _menuHiddenRenderers.Clear();
        _menuHiddenRendererStates.Clear();

        if (_menuRenderSettingsSaved)
        {
            RenderSettings.ambientLight = _menuAmbientLight;
            RenderSettings.ambientIntensity = _menuAmbientIntensity;
            RenderSettings.reflectionIntensity = _menuReflectionIntensity;
            RenderSettings.fog = _menuFog;
            RenderSettings.fogColor = _menuFogColor;
            RenderSettings.fogDensity = _menuFogDensity;
            RenderSettings.fogStartDistance = _menuFogStartDistance;
            RenderSettings.fogEndDistance = _menuFogEndDistance;
            RenderSettings.skybox = _menuOriginalSkybox;
            DynamicGI.UpdateEnvironment();
            _menuOriginalSkybox = null;
            _menuRenderSettingsSaved = false;
        }

        if (_menuSkyboxMaterial != null)
        {
            UnityEngine.Object.Destroy(_menuSkyboxMaterial);
            _menuSkyboxMaterial = null;
        }
        UnloadTlanSkyboxBundle();

    }

    public static bool TryInstallPatch()
    {
        _adapterConfig ??= LoadAdapterConfig();
        TryInstallSettingsPatch();
        if (!_adapterConfig.oplArenaEnabled)
        {
            return false;
        }

        if (_patchInstalled)
        {
            return true;
        }

        // Avoid Harmony/type reflection until Puck has actually loaded TLAN.
        // Companion often starts several seconds before workshop mods are added.
        if (!IsTlanAssemblyLoaded())
        {
            return false;
        }

        try
        {
            Type arenaBundleType = AccessTools.TypeByName(ArenaBundleTypeName);
            if (arenaBundleType == null)
            {
                return false;
            }

            MethodInfo resolver = AccessTools.Method(arenaBundleType, ResolverMethodName, Type.EmptyTypes);
            if (resolver == null)
            {
                Debug.LogWarning("[SydneyTLANArena] TLAN ArenaBundle.ResolveAssets() was not found.");
                return false;
            }

            _arenaPrefabProperty = AccessTools.Property(arenaBundleType, "ArenaPrefab");
            _bundleFolderProperty = AccessTools.Property(arenaBundleType, "BundleFolder");
            if (_arenaPrefabProperty == null || !_arenaPrefabProperty.CanWrite || _bundleFolderProperty == null || !_bundleFolderProperty.CanWrite)
            {
                Debug.LogWarning("[SydneyTLANArena] TLAN ArenaBundle properties were not writable.");
                return false;
            }

            _harmony ??= new Harmony(HarmonyId);
            _harmony.Patch(resolver, postfix: new HarmonyMethod(typeof(TlanSydneyAdapter), nameof(AfterResolveAssets)));

            Type arenaSpawnerType = AccessTools.TypeByName("TLANArena.Scenery.ArenaSpawner");
            MethodInfo spawn = arenaSpawnerType == null
                ? null
                : AccessTools.Method(arenaSpawnerType, "Spawn", new[] { typeof(MonoBehaviour) });
            _arenaRootProperty = arenaSpawnerType == null
                ? null
                : AccessTools.Property(arenaSpawnerType, "Root");
            if (spawn == null || _arenaRootProperty == null)
            {
                Debug.LogWarning("[SydneyTLANArena] TLAN ArenaSpawner.Spawn() was not found; the Sydney backdrop cannot be filtered.");
            }
            else
            {
                _harmony.Patch(spawn, postfix: new HarmonyMethod(typeof(TlanSydneyAdapter), nameof(AfterArenaSpawn)));
            }

            Type floodlightsType = AccessTools.TypeByName("TLANArena.Lighting.ArenaFloodlights");
            _tlanFloodlightsOn = floodlightsType == null ? null : AccessTools.Property(floodlightsType, "IsOn");
            Type timeType = AccessTools.TypeByName("TLANArena.Lighting.TimeOfDay");
            _tlanEffectiveHours = timeType == null ? null : AccessTools.Method(timeType, "EffectiveHours", Type.EmptyTypes);
            _tlanSunHeight = timeType == null ? null : AccessTools.Method(timeType, "SunHeight", new[] { typeof(float) });
            Type clientSettingsType = AccessTools.TypeByName("TLANArena.Config.ClientSettings");
            foreach (string name in new[] { "FloodlightsEnabled", "FloodlightIntensity", "FloodlightOffIntensity", "FloodlightColorEnabled", "FloodlightColor", "FloodlightOnElevationDeg", "FloodlightHysteresisDeg" })
            {
                _tlanLightingSettings[name] = clientSettingsType == null ? null : AccessTools.Property(clientSettingsType, name);
            }
            MethodInfo thresholdGetter = _tlanLightingSettings["FloodlightOnElevationDeg"]?.GetGetMethod(true);
            if (thresholdGetter != null)
            {
                // TLAN uses this value for BOTH lamp activation and its main
                // directional night-shadow key. A legacy 90-degree setting
                // otherwise replaces the natural sun throughout daylight.
                _harmony.Patch(thresholdGetter, postfix: new HarmonyMethod(typeof(TlanSydneyAdapter), nameof(AfterFloodlightThresholdRead)));
            }
            MethodInfo attachFloodlights = floodlightsType == null
                ? null
                : AccessTools.Method(floodlightsType, "Attach", new[] { typeof(GameObject) });
            if (attachFloodlights != null)
            {
                _harmony.Patch(attachFloodlights, prefix: new HarmonyMethod(typeof(TlanSydneyAdapter), nameof(BeforeFloodlightAttach)));
            }
            else
            {
                Debug.LogWarning("[SydneyTLANArena] TLAN ArenaFloodlights.Attach() was not found; runtime Sydney lights cannot be created.");
            }

            Type chatManagerType = AccessTools.TypeByName("ChatManager");
            MethodInfo sendChat = chatManagerType == null
                ? null
                : AccessTools.Method(chatManagerType, "Client_SendChatMessageRpc");
            if (sendChat != null)
            {
                _harmony.Patch(sendChat, postfix: new HarmonyMethod(typeof(TlanSydneyAdapter), nameof(AfterChatMessageSent)));
            }
            else
            {
                Debug.LogWarning("[SydneyTLANArena] ChatManager.Client_SendChatMessageRpc() was not found; warmup siren commands are unavailable.");
            }

            _patchInstalled = true;
            Debug.Log("[SydneyTLANArena] Connected to TLAN Arena. Sydney prefab will use TLAN skybox and lighting controls.");
            ApplySydneyAssets();
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogError("[SydneyTLANArena] Could not install the TLAN adapter: " + ex);
            return false;
        }
    }

    private static void TryInstallSettingsPatch()
    {
        if (_settingsPatchInstalled)
        {
            return;
        }

        try
        {
            MethodInfo initialize = AccessTools.Method(typeof(UISettings), "Initialize", Type.EmptyTypes);
            if (initialize == null)
            {
                return;
            }

            _harmony ??= new Harmony(HarmonyId);
            _harmony.Patch(initialize, postfix: new HarmonyMethod(typeof(TlanSydneyAdapter), nameof(AfterSettingsInitialized)));
            _settingsPatchInstalled = true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SydneyTLANArena] Could not add the OPL ARENA Settings > Game toggle: " + ex.Message);
        }
    }

    private static void AfterResolveAssets()
    {
        try
        {
            if (!IsOplArenaEnabled())
            {
                return;
            }
            ApplySydneyAssets();
        }
        catch (Exception ex)
        {
            Debug.LogError("[SydneyTLANArena] Could not replace the TLAN arena prefab with Sydney: " + ex);
        }
    }

    private static void AfterChatMessageSent(string content)
    {
        if (!IsOplArenaEnabled())
        {
            return;
        }
        SydneyGoalSirenController.TryHandleWarmupCommand(content);
    }

    private static bool ApplySydneyAssets()
    {
        if (!IsOplArenaEnabled())
        {
            return false;
        }
        if (!LoadSydneyPrefab())
        {
            return false;
        }

        _arenaPrefabProperty.SetValue(null, _sydneyPrefab, null);
        _bundleFolderProperty.SetValue(null, Path.GetDirectoryName(GetSydneyBundlePath()), null);
        Debug.Log("[SydneyTLANArena] Applied Sydney arena prefab and metadata source. Reload the arena/level to use it if one is already spawned.");
        return true;
    }

    private static void AfterArenaSpawn()
    {
        try
        {
            if (!IsOplArenaEnabled())
            {
                return;
            }
            if (_arenaRootProperty == null)
            {
                return;
            }

            GameObject arenaRoot = _arenaRootProperty.GetValue(null, null) as GameObject;
            if (arenaRoot == null)
            {
                return;
            }

            int disabled = 0;
            Renderer[] renderers = arenaRoot.GetComponentsInChildren<Renderer>(true);
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null || !IsSydneySkyRenderer(renderer))
                {
                    continue;
                }

                renderer.enabled = false;
                disabled++;
            }

            if (disabled > 0)
            {
                Debug.Log("[SydneyTLANArena] Disabled " + disabled + " embedded Sydney sky/backdrop renderer(s); TLAN skybox remains active.");
            }
            else
            {
                Debug.Log("[SydneyTLANArena] No embedded Sydney sky/backdrop renderer matched the filter.");
            }

            ApplyOverheadNettingVisibility(arenaRoot);
            ApplyIceReflectionFilter(arenaRoot);

            SydneyGoalSirenController sirenController = arenaRoot.GetComponent<SydneyGoalSirenController>();
            if (sirenController == null)
            {
                sirenController = arenaRoot.AddComponent<SydneyGoalSirenController>();
            }
            SydneyAdapterConfig sirenConfig = _adapterConfig ?? LoadAdapterConfig();
            sirenController.Initialize(arenaRoot, sirenConfig.goalSirenIntensityMultiplier, sirenConfig.goalSirenHousingGlowMultiplier);

            // Some TLAN builds do not invoke their native floodlight attachment
            // successfully for the Sydney hierarchy. Ensure Companion still owns
            // its visual lighting in that case, without creating a duplicate when
            // the normal TLAN hook already ran.
            if (arenaRoot.transform.Find("SydneyTLANArenaRuntimeLights") == null)
            {
                BeforeFloodlightAttach(arenaRoot);
            }
        }
        catch (Exception ex)
        {
            Debug.LogError("[SydneyTLANArena] Could not hide Sydney's embedded sky/backdrop: " + ex);
        }
    }

    private static void BeforeFloodlightAttach(GameObject arenaRoot)
    {
        try
        {
            if (!IsOplArenaEnabled())
            {
                return;
            }
            if (arenaRoot == null || arenaRoot.transform.Find("SydneyTLANArenaRuntimeLights") != null)
            {
                return;
            }

            GameObject runtimeLights = new GameObject("SydneyTLANArenaRuntimeLights");
            runtimeLights.transform.SetParent(arenaRoot.transform, false);
            bool menuPreview = arenaRoot.GetComponent<SydneyMenuBackdropMarker>() != null;
            _adapterConfig = LoadAdapterConfig();
            // Keep scenery shadows tied to TLAN's main directional light.
            // Fixed stick shadows are provided independently below.
            bool floodlightShadows = false;
            Light[] nativeFloodlights = menuPreview ? new Light[0] : FindNativeFloodlights(arenaRoot, runtimeLights);

            ResolveFloodlightTransforms(arenaRoot, nativeFloodlights, out Vector3[] positions, out Vector3[] directions);
            Texture2D panelCookie = menuPreview ? null : CreateFloodlightCookie();
            string tlanFloodlightPrefix = GetTlanClientSettingString("FloodlightPrefix", "Floodlight_");
            string tlanFloodlightChildName = GetTlanClientSettingString("FloodlightChildName", "Spot Light");
            for (int i = 0; !menuPreview && i < positions.Length; i++)
            {
                Vector3 position = positions[i];
                GameObject lightRoot = new GameObject(tlanFloodlightPrefix + i);
                lightRoot.transform.SetParent(runtimeLights.transform, false);
                lightRoot.transform.localPosition = position;
                lightRoot.transform.localRotation = Quaternion.LookRotation(directions[i], Vector3.up);

                GameObject lightObject = new GameObject(tlanFloodlightChildName);
                lightObject.transform.SetParent(lightRoot.transform, false);
                Light light = lightObject.AddComponent<Light>();
                light.type = LightType.Spot;
                light.range = 220f;
                light.spotAngle = 95f;
                light.innerSpotAngle = 55f;
                light.intensity = 0f;
                light.color = Color.white;
                light.cookie = panelCookie;
                light.shadows = floodlightShadows ? LightShadows.Soft : LightShadows.None;
                light.shadowStrength = floodlightShadows ? 0.85f : 0f;
                light.shadowBias = floodlightShadows ? 0.03f : 0f;
                light.shadowNormalBias = floodlightShadows ? 0.4f : 0f;
                light.shadowNearPlane = floodlightShadows ? 0.5f : 0.1f;
                light.renderMode = LightRenderMode.ForcePixel;
                light.cullingMask = ~0;
                light.enabled = false;
            }

            Light[] runtimeLightComponents = runtimeLights.GetComponentsInChildren<Light>(true);
            if (!menuPreview)
            {
                SydneyFloodlightIntensity intensityControl = runtimeLights.AddComponent<SydneyFloodlightIntensity>();
                intensityControl.Initialize(
                    runtimeLightComponents,
                    _adapterConfig.floodlightIntensityMultiplier,
                    _adapterConfig.floodlightIntensityMax,
                    nativeFloodlights,
                    401.73407f,
                    arenaRoot);
                intensityControl.SetShadowsEnabled(floodlightShadows);
            }

            Renderer lampRenderer = FindRenderer(arenaRoot, "Flood_Lamps");
            Renderer floodlightStructureRenderer = FindRenderer(arenaRoot, "Floodlights");
            if (lampRenderer != null)
            {
                lampRenderer.shadowCastingMode = menuPreview
                    ? UnityEngine.Rendering.ShadowCastingMode.Off
                    : UnityEngine.Rendering.ShadowCastingMode.On;
            }
            if (floodlightStructureRenderer != null)
            {
                floodlightStructureRenderer.shadowCastingMode = menuPreview
                    ? UnityEngine.Rendering.ShadowCastingMode.Off
                    : UnityEngine.Rendering.ShadowCastingMode.On;
            }
            if (lampRenderer != null)
            {
                SydneyLampGlow glow = runtimeLights.AddComponent<SydneyLampGlow>();
                glow.Initialize(lampRenderer, runtimeLightComponents, _adapterConfig.floodlightEmissionMultiplier, _adapterConfig.floodlightIntensityMax);
            }
            else
            {
                Debug.LogWarning("[SydneyTLANArena] The Sydney Flood_Lamps mesh was not found; runtime lights will have no visible lamp emission.");
            }

            if (!menuPreview)
            {
                SydneyFloodlightFieldIllumination fieldIllumination = runtimeLights.AddComponent<SydneyFloodlightFieldIllumination>();
                fieldIllumination.Initialize(
                    runtimeLightComponents,
                    positions,
                    panelCookie,
                    _adapterConfig.floodlightFieldIlluminationMultiplier,
                    arenaRoot);
                if (_adapterConfig.stickShadows)
                {
                    runtimeLights.AddComponent<SydneyStickShadows>();
                }
                SydneyArenaSurfaceLighting surfaceLighting = runtimeLights.AddComponent<SydneyArenaSurfaceLighting>();
                surfaceLighting.Initialize(arenaRoot, runtimeLightComponents, _adapterConfig.iceReflectionFilter);
            }

            Debug.Log("[SydneyTLANArena] Created " + (menuPreview ? "lightweight menu floodlight panels" : "4 runtime floodlights at the Sydney lamp-array positions") +
                      " (native source candidates=" + nativeFloodlights.Length + ", TLAN prefix='" + tlanFloodlightPrefix + "', Companion-owned state fallback enabled).");
        }
        catch (Exception ex)
        {
            Debug.LogError("[SydneyTLANArena] Could not create Sydney runtime floodlights: " + ex);
        }
    }

    private static string GetTlanClientSettingString(string propertyName, string fallback)
    {
        try
        {
            Type settingsType = AccessTools.TypeByName("TLANArena.Config.ClientSettings");
            PropertyInfo property = settingsType == null
                ? null
                : AccessTools.Property(settingsType, propertyName);
            string value = property?.GetValue(null, null) as string;
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }
        catch
        {
            return fallback;
        }
    }

    private static Renderer FindRenderer(GameObject root, string objectName)
    {
        Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] != null && string.Equals(renderers[i].gameObject.name, objectName, StringComparison.OrdinalIgnoreCase))
            {
                return renderers[i];
            }
        }

        return null;
    }

    private static Light[] FindNativeFloodlights(GameObject arenaRoot, GameObject runtimeLights)
    {
        if (arenaRoot == null)
        {
            return new Light[0];
        }

        List<Light> matches = new List<Light>();
        Light[] lights = arenaRoot.GetComponentsInChildren<Light>(true);
        for (int i = 0; i < lights.Length; i++)
        {
            Light light = lights[i];
            if (light == null || (runtimeLights != null && light.transform.IsChildOf(runtimeLights.transform)))
            {
                continue;
            }

            Transform current = light.transform.parent;
            bool underFloodlight = false;
            while (current != null && current != arenaRoot.transform.parent)
            {
                if (current.name.IndexOf("Flood_Lamps", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    current.name.IndexOf("Floodlight", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    underFloodlight = true;
                    break;
                }
                current = current.parent;
            }

            if (underFloodlight)
            {
                matches.Add(light);
            }
        }

        Debug.Log("[SydneyTLANArena] Companion found " + matches.Count +
                  " native floodlight source(s) under the Sydney prefab; native names are treated as optional compatibility hints.");
        return matches.ToArray();
    }

    private static void ResolveFloodlightTransforms(GameObject arenaRoot, Light[] nativeFloodlights, out Vector3[] positions, out Vector3[] directions)
    {
        positions = new[]
        {
            new Vector3(-48.22f, 42f, -71.46f),
            new Vector3(-48.22f, 42f, 71.46f),
            new Vector3(48.22f, 42f, -71.46f),
            new Vector3(48.22f, 42f, 71.46f)
        };
        directions = new[]
        {
            new Vector3(0.7071f, 0f, 0.7071f),
            new Vector3(0.7071f, 0f, -0.7071f),
            new Vector3(-0.7071f, 0f, 0.7071f),
            new Vector3(-0.7071f, 0f, -0.7071f)
        };

        if (arenaRoot == null || nativeFloodlights == null || nativeFloodlights.Length == 0)
        {
            return;
        }

        List<Light> sources = new List<Light>();
        for (int i = 0; i < nativeFloodlights.Length; i++)
        {
            Light source = nativeFloodlights[i];
            if (source != null && !sources.Contains(source))
            {
                sources.Add(source);
            }
        }

        sources.Sort((left, right) =>
        {
            Vector3 leftPosition = left.transform.position;
            Vector3 rightPosition = right.transform.position;
            int xComparison = leftPosition.x.CompareTo(rightPosition.x);
            return xComparison != 0 ? xComparison : leftPosition.z.CompareTo(rightPosition.z);
        });

        int count = Mathf.Min(positions.Length, sources.Count);
        for (int i = 0; i < count; i++)
        {
            Light source = sources[i];
            positions[i] = arenaRoot.transform.InverseTransformPoint(source.transform.position);
            Vector3 localDirection = arenaRoot.transform.InverseTransformDirection(source.transform.forward).normalized;
            if (localDirection.sqrMagnitude > 0.001f)
            {
                directions[i] = localDirection;
            }
        }

        if (count > 0)
        {
            Debug.Log("[SydneyTLANArena] Runtime floodlight transforms resolved from the Sydney prefab's native lamp sources.");
        }
    }

    private static Texture2D CreateFloodlightCookie()
    {
        const int size = 256;
        Texture2D cookie = new Texture2D(size, size, TextureFormat.RGBA32, false, true)
        {
            name = "Sydney Floodlight Rectangular Cookie (Runtime)",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.HideAndDontSave
        };

        float halfWidth = 0.82f;
        float halfHeight = halfWidth / (4.31f / 3.20f);
        float feather = 0.055f;
        Color[] pixels = new Color[size * size];
        for (int y = 0; y < size; y++)
        {
            float v = ((y + 0.5f) / size) * 2f - 1f;
            for (int x = 0; x < size; x++)
            {
                float u = ((x + 0.5f) / size) * 2f - 1f;
                float distanceToEdge = Mathf.Min(halfWidth - Mathf.Abs(u), halfHeight - Mathf.Abs(v));
                float mask = Mathf.Clamp01(distanceToEdge / feather);
                pixels[y * size + x] = new Color(mask, mask, mask, mask);
            }
        }

        cookie.SetPixels(pixels);
        cookie.Apply(false, true);
        return cookie;
    }

    private static void ApplyIceReflectionFilter(GameObject arenaRoot)
    {
        try
        {
            if (arenaRoot == null || arenaRoot.GetComponent<SydneyIceReflectionFilterMarker>() != null)
            {
                return;
            }

            SydneyAdapterConfig config = _adapterConfig ?? LoadAdapterConfig();
            bool tuneIceMaterials = config.iceReflectionFilter;

            Renderer[] renderers = arenaRoot.GetComponentsInChildren<Renderer>(true);
            int tunedRenderers = 0;
            int tunedMaterials = 0;
            const uint floodlightRenderingLayer = 1u << 1;
            const uint fieldIlluminationRenderingLayer = 1u << 2;
            for (int rendererIndex = 0; rendererIndex < renderers.Length; rendererIndex++)
            {
                Renderer renderer = renderers[rendererIndex];
                if (renderer == null)
                {
                    continue;
                }

                bool iceRenderer = LooksLikeIce(renderer);
                bool fieldSurfaceRenderer = LooksLikeFieldSurface(renderer);
                uint renderingLayerMask = renderer.renderingLayerMask;
                if (renderingLayerMask == 0u)
                {
                    renderingLayerMask = 1u;
                }
                if (fieldSurfaceRenderer)
                {
                    // Keep the base rendering layer so TLAN's natural sun
                    // still illuminates the field during daylight.
                    renderingLayerMask |= 1u;
                    renderingLayerMask &= ~floodlightRenderingLayer;
                    renderingLayerMask |= fieldIlluminationRenderingLayer;
                }
                else
                {
                    renderingLayerMask |= floodlightRenderingLayer;
                }
                renderer.renderingLayerMask = renderingLayerMask;

                if (!iceRenderer || !tuneIceMaterials)
                {
                    continue;
                }

                Material[] materials = renderer.materials;
                bool tunedRenderer = false;
                for (int materialIndex = 0; materialIndex < materials.Length; materialIndex++)
                {
                    Material material = materials[materialIndex];
                    if (material == null || material.shader == null || material.shader.name.IndexOf("Lit", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    bool tunedMaterial = false;

                    if (material.HasProperty("_SpecularHighlights"))
                    {
                        material.SetFloat("_SpecularHighlights", 0f);
                        tunedMaterial = true;
                        tunedRenderer = true;
                    }
                    material.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
                    tunedMaterial = true;
                    tunedRenderer = true;

                    if (tunedMaterial)
                    {
                        tunedMaterials++;
                    }
                }

                if (tunedRenderer)
                {
                    tunedRenderers++;
                }
            }

            SydneyFloodlightIntensity[] floodlightControllers = arenaRoot.GetComponentsInChildren<SydneyFloodlightIntensity>(true);
            for (int controllerIndex = 0; controllerIndex < floodlightControllers.Length; controllerIndex++)
            {
                floodlightControllers[controllerIndex].SetRenderingLayerMask((int)floodlightRenderingLayer);
            }

            arenaRoot.AddComponent<SydneyIceReflectionFilterMarker>();
            Debug.Log("[SydneyTLANArena] Ice reflection filter applied to " + tunedRenderers +
                      " ice renderer(s) and " + tunedMaterials + " material(s); field surfaces use the adjustable floodlight illumination layer." +
                      (tuneIceMaterials ? string.Empty : " Ice material tuning is disabled in SydneyTLANArena.json."));
        }
        catch (Exception ex)
        {
            Debug.LogError("[SydneyTLANArena] Could not apply the ice reflection filter: " + ex);
        }
    }

    private static void ApplyOverheadNettingVisibility(GameObject arenaRoot)
    {
        SydneyAdapterConfig config = _adapterConfig ?? LoadAdapterConfig();
        if (config.overheadNettingEnabled)
        {
            Debug.Log("[SydneyTLANArena] Overhead netting is enabled in SydneyTLANArena.json.");
            return;
        }

        Renderer[] sceneRenderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
        Renderer[] arenaRenderers = arenaRoot.GetComponentsInChildren<Renderer>(true);
        HashSet<Renderer> renderers = new HashSet<Renderer>();
        for (int i = 0; i < sceneRenderers.Length; i++)
        {
            if (sceneRenderers[i] != null)
            {
                renderers.Add(sceneRenderers[i]);
            }
        }
        for (int i = 0; i < arenaRenderers.Length; i++)
        {
            if (arenaRenderers[i] != null)
            {
                renderers.Add(arenaRenderers[i]);
            }
        }

        int hidden = 0;
        foreach (Renderer renderer in renderers)
        {
            if (renderer == null || !IsOverheadNetting(renderer))
            {
                continue;
            }

            renderer.enabled = false;
            hidden++;
        }

        Debug.Log("[SydneyTLANArena] Overhead netting is disabled by default; hidden " + hidden + " renderer(s). The Sydney Goal_Nets end-netting mesh was included; goal-cage netting remains excluded.");
    }

    private static bool IsOverheadNetting(Renderer renderer)
    {
        string path = GetTransformPath(renderer.transform);
        bool sydneyGoalNets = path.IndexOf("OplSydney_Model/Goal_Nets", StringComparison.OrdinalIgnoreCase) >= 0;
        if (sydneyGoalNets)
        {
            // The Sydney bundle does not contain a separate object named for the
            // upper end-netting. Its Goal_Nets renderer is the end-netting mesh:
            // world Z +/-45.9, world Y 2.93..6.35. It is not the goal cage net.
            return true;
        }

        if (path.IndexOf("Goal", StringComparison.OrdinalIgnoreCase) >= 0 ||
            path.IndexOf("Goal Nets", StringComparison.OrdinalIgnoreCase) >= 0 ||
            path.IndexOf("GoalNet", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return false;
        }

        string objectName = renderer.gameObject.name;
        string materialName = string.Empty;
        Material[] materials = renderer.sharedMaterials;
        for (int i = 0; i < materials.Length; i++)
        {
            if (materials[i] != null)
            {
                materialName += " " + materials[i].name;
            }
        }

        bool namedNetting = path.IndexOf("netting", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            path.IndexOf("net", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            materialName.IndexOf("net", StringComparison.OrdinalIgnoreCase) >= 0;
        if (!namedNetting)
        {
            return false;
        }

        Vector3 centre = renderer.bounds.center;
        return centre.y > 3.5f && renderer.bounds.max.y > 4.5f ||
               objectName.IndexOf("netting", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string GetTransformPath(Transform transform)
    {
        string path = transform == null ? string.Empty : transform.name;
        Transform parent = transform == null ? null : transform.parent;
        while (parent != null)
        {
            path = parent.name + "/" + path;
            parent = parent.parent;
        }

        return path;
    }

    private static bool LooksLikeIce(Renderer renderer)
    {
        string objectName = renderer.gameObject.name;
        string materialName = string.Empty;
        Material[] materials = renderer.sharedMaterials;
        for (int i = 0; i < materials.Length; i++)
        {
            if (materials[i] != null)
            {
                materialName += " " + materials[i].name;
            }
        }

        bool namedIce = objectName.IndexOf("ice", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        materialName.IndexOf("ice", StringComparison.OrdinalIgnoreCase) >= 0;
        Vector3 size = renderer.bounds.size;
        if (namedIce && size.x > 20f && size.z > 20f && size.y < 5f)
        {
            return true;
        }

        string objectNameLower = objectName.ToLowerInvariant();
        if ((objectNameLower == "rink" || objectNameLower == "rink floor" || objectNameLower == "floor") &&
            size.x > 50f && size.z > 25f && size.y < 5f)
        {
            return true;
        }

        Vector3 centre = renderer.bounds.center;
        return size.x > 60f && size.x < 110f &&
               size.z > 30f && size.z < 70f &&
               size.y < 3f && centre.y > -2f && centre.y < 4f;
    }

    private static bool LooksLikeFieldSurface(Renderer renderer)
    {
        if (renderer == null || LooksLikeIce(renderer))
        {
            return true;
        }

        string objectName = renderer.gameObject.name;
        string materialName = string.Empty;
        Material[] materials = renderer.sharedMaterials;
        for (int i = 0; i < materials.Length; i++)
        {
            if (materials[i] != null)
            {
                materialName += " " + materials[i].name;
            }
        }

        string combined = (objectName + " " + materialName).ToLowerInvariant();
        return combined.IndexOf("board", StringComparison.Ordinal) >= 0 ||
               combined.IndexOf("dasher", StringComparison.Ordinal) >= 0 ||
               combined.IndexOf("kickplate", StringComparison.Ordinal) >= 0 ||
               combined.IndexOf("rink wall", StringComparison.Ordinal) >= 0 ||
               combined.IndexOf("rinkwall", StringComparison.Ordinal) >= 0 ||
               combined.IndexOf("barrier glass", StringComparison.Ordinal) >= 0 ||
               combined.IndexOf("plexi", StringComparison.Ordinal) >= 0;
    }

    private static SydneyAdapterConfig LoadAdapterConfig()
    {
        SydneyAdapterConfig config = new SydneyAdapterConfig();
        bool migratedIntensity = false;
        bool migratedGoalLight = false;
        try
        {
            string configPath = ServerFileSystemPaths.GetWritableConfigPath("SydneyTLANArena.json");
            if (File.Exists(configPath))
            {
                string json = File.ReadAllText(configPath);
                SydneyAdapterConfig loaded = JsonUtility.FromJson<SydneyAdapterConfig>(json);
                if (loaded != null)
                {
                    bool hasSavedSirenIntensity = json.IndexOf("\"goalSirenIntensityMultiplier\"", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool replacedLegacySirenDefault = false;
                    if (json.IndexOf("\"oplArenaEnabled\"", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        loaded.oplArenaEnabled = true;
                    }
                    if (json.IndexOf("\"stickShadows\"", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        loaded.stickShadows = true;
                    }
                    if (json.IndexOf("\"floodlightFieldIlluminationMultiplier\"", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        loaded.floodlightFieldIlluminationMultiplier = 9f;
                    }
                    if (!hasSavedSirenIntensity)
                    {
                        loaded.goalSirenIntensityMultiplier = SydneyAdapterConfig.DefaultSirenBeamIntensity;
                    }
                    if (json.IndexOf("\"goalSirenIntensityScaleVersion\"", StringComparison.OrdinalIgnoreCase) < 0 || loaded.goalSirenIntensityScaleVersion < 1)
                    {
                        // The original 6x value was the built-in default, not a
                        // deliberate player tuning. Use the current defaults
                        // while preserving other custom values.
                        if (Mathf.Approximately(loaded.goalSirenIntensityMultiplier, 6f))
                        {
                            loaded.goalSirenIntensityMultiplier = SydneyAdapterConfig.DefaultSirenBeamIntensity;
                            replacedLegacySirenDefault = true;
                        }
                        loaded.goalSirenIntensityScaleVersion = 1;
                        migratedGoalLight = true;
                    }
                    if (json.IndexOf("\"goalSirenHousingGlowMultiplier\"", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        // The former combined slider drove emission with its
                        // square root. Preserve that glow on the new linear
                        // scale while retaining the saved beam intensity.
                        loaded.goalSirenHousingGlowMultiplier = hasSavedSirenIntensity && !replacedLegacySirenDefault
                            ? Mathf.Round(Mathf.Sqrt(Mathf.Clamp(loaded.goalSirenIntensityMultiplier,
                                SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity)) * 100f) / 100f
                            : SydneyAdapterConfig.DefaultSirenHousingGlow;
                        migratedGoalLight = true;
                    }
                    if (json.IndexOf("\"goalSirenRotationSpeedMultiplier\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        migratedGoalLight = true;
                    }
                    if (json.IndexOf("\"floodlightIntensityScaleVersion\"", StringComparison.OrdinalIgnoreCase) < 0 || loaded.floodlightIntensityScaleVersion < 3)
                    {
                        // v2 could save its migration marker while leaving the
                        // old 5x multiplier on disk. Repair that combination,
                        // including the old field default, without discarding
                        // a field multiplier the player already tuned.
                        loaded.floodlightIntensityMultiplier = 1f;
                        loaded.floodlightIntensityMax = 500f;
                        if (Mathf.Approximately(loaded.floodlightFieldIlluminationMultiplier, 1.5f)) loaded.floodlightFieldIlluminationMultiplier = 9f;
                        loaded.floodlightIntensityScaleVersion = 3;
                        migratedIntensity = true;
                    }
                    config = loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SydneyTLANArena] Could not read SydneyTLANArena.json; using default floodlight intensity settings: " + ex.Message);
        }

        config.floodlightIntensityMultiplier = 1f;
        config.floodlightIntensityMax = 500f;
        config.floodlightEmissionMultiplier = Mathf.Clamp(config.floodlightEmissionMultiplier, 0.1f, 10f);
        config.floodlightFieldIlluminationMultiplier = Mathf.Clamp(config.floodlightFieldIlluminationMultiplier, 0f, 20f);
        config.floodlightIntensityScaleVersion = 3;
        if (config.floodlightReflectionMultiplier < 0f)
        {
            config.floodlightReflectionMultiplier = 1f;
        }
        config.floodlightReflectionMultiplier = Mathf.Clamp(config.floodlightReflectionMultiplier, 0f, 5f);
        config.goalSirenIntensityMultiplier = Mathf.Clamp(config.goalSirenIntensityMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
        config.goalSirenHousingGlowMultiplier = Mathf.Clamp(config.goalSirenHousingGlowMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
        config.goalSirenIntensityScaleVersion = 1;
        Debug.Log("[SydneyTLANArena] Floodlight intensity multiplier=" + config.floodlightIntensityMultiplier.ToString("0.##") +
                  "x, effective maximum=" + config.floodlightIntensityMax.ToString("0.#") + ".");
        if (migratedIntensity || migratedGoalLight) SaveAdapterConfig(config);
        return config;
    }

    private static void SaveAdapterConfig(SydneyAdapterConfig config)
    {
        try
        {
            string configPath = ServerFileSystemPaths.GetWritableConfigPath("SydneyTLANArena.json");
            var settings = File.Exists(configPath)
                ? System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>>(File.ReadAllText(configPath))
                : null;
            if (settings == null)
            {
                File.WriteAllText(configPath, JsonUtility.ToJson(config, true));
                return;
            }
            using var value = System.Text.Json.JsonDocument.Parse(config.oplArenaEnabled ? "true" : "false");
            settings["oplArenaEnabled"] = value.RootElement.Clone();
            using var fieldIlluminationValue = System.Text.Json.JsonDocument.Parse(
                config.floodlightFieldIlluminationMultiplier.ToString("0.###", CultureInfo.InvariantCulture));
            settings["floodlightFieldIlluminationMultiplier"] = fieldIlluminationValue.RootElement.Clone();
            using var intensityScaleVersionValue = System.Text.Json.JsonDocument.Parse(config.floodlightIntensityScaleVersion.ToString(CultureInfo.InvariantCulture));
            settings["floodlightIntensityScaleVersion"] = intensityScaleVersionValue.RootElement.Clone();
            using var intensityMultiplierValue = System.Text.Json.JsonDocument.Parse(config.floodlightIntensityMultiplier.ToString(CultureInfo.InvariantCulture));
            settings["floodlightIntensityMultiplier"] = intensityMultiplierValue.RootElement.Clone();
            using var intensityMaximumValue = System.Text.Json.JsonDocument.Parse(config.floodlightIntensityMax.ToString(CultureInfo.InvariantCulture));
            settings["floodlightIntensityMax"] = intensityMaximumValue.RootElement.Clone();
            using var goalLightValue = System.Text.Json.JsonDocument.Parse(config.goalSirenIntensityMultiplier.ToString(CultureInfo.InvariantCulture));
            settings["goalSirenIntensityMultiplier"] = goalLightValue.RootElement.Clone();
            using var goalLightVersionValue = System.Text.Json.JsonDocument.Parse(config.goalSirenIntensityScaleVersion.ToString(CultureInfo.InvariantCulture));
            settings["goalSirenIntensityScaleVersion"] = goalLightVersionValue.RootElement.Clone();
            using var goalHousingGlowValue = System.Text.Json.JsonDocument.Parse(config.goalSirenHousingGlowMultiplier.ToString(CultureInfo.InvariantCulture));
            settings["goalSirenHousingGlowMultiplier"] = goalHousingGlowValue.RootElement.Clone();
            settings.Remove("goalSirenRotationSpeedMultiplier");
            File.WriteAllText(configPath, System.Text.Json.JsonSerializer.Serialize(settings,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SydneyTLANArena] Could not save the OPL ARENA setting: " + ex.Message);
        }
    }

    private static TlanMenuRenderConfig LoadTlanMenuRenderConfig()
    {
        TlanMenuRenderConfig config = new TlanMenuRenderConfig();
        try
        {
            string configPath = Path.Combine(ServerFileSystemPaths.GetConfigDirectoryPath(), "TLANArena", "client.json");
            if (File.Exists(configPath))
            {
                TlanMenuRenderConfig loaded = JsonUtility.FromJson<TlanMenuRenderConfig>(File.ReadAllText(configPath));
                if (loaded != null)
                {
                    config = loaded;
                }
            }
            else
            {
                Debug.LogWarning("[SydneyTLANArena] TLAN client.json was not found; using the menu's 12:00 AM fallback render profile.");
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SydneyTLANArena] Could not read TLAN client.json for the locker-room render profile; using defaults: " + ex.Message);
        }

        config.manualHour = Mathf.Repeat(config.manualHour, 24f);
        config.sunIntensityScale = Mathf.Max(0f, config.sunIntensityScale);
        config.floodlightIntensity = Mathf.Max(0f, config.floodlightIntensity);
        config.floodlightOffIntensity = Mathf.Max(0f, config.floodlightOffIntensity);
        config.bloomIntensity = Mathf.Max(0f, config.bloomIntensity);
        config.fogNightStart = Mathf.Max(0f, config.fogNightStart);
        config.fogNightEnd = Mathf.Max(config.fogNightStart + 1f, config.fogNightEnd);
        config.fogDayStart = Mathf.Max(0f, config.fogDayStart);
        config.fogDayEnd = Mathf.Max(config.fogDayStart + 1f, config.fogDayEnd);
        return config;
    }

    internal static bool TryGetIndependentFloodlightState(GameObject arenaRoot, out bool enabled, out float baseIntensity, out Color colour)
    {
        TlanMenuRenderConfig config = _runtimeLightingConfig ?? (_runtimeLightingConfig = LoadTlanMenuRenderConfig());
        baseIntensity = Mathf.Max(0f, config.floodlightIntensity);
        colour = config.floodlightColorEnabled ? config.floodlightColor : Color.white;

        // Read live settings, including changes in F4, instead of retaining a
        // stale copy of client.json. Never derive time from the directional
        // light: TLAN tilts it overhead to create reliable night shadows.
        bool lampsEnabled = ReadTlanLightingSetting("FloodlightsEnabled", config.floodlightsEnabled);
        baseIntensity = ReadTlanLightingSetting("FloodlightIntensity", config.floodlightIntensity);
        colour = ReadTlanLightingSetting("FloodlightColorEnabled", config.floodlightColorEnabled)
            ? ReadTlanLightingSetting("FloodlightColor", config.floodlightColor) : Color.white;
        if (!lampsEnabled)
        {
            enabled = false;
            baseIntensity = 0f;
            return true;
        }

        if (_tlanFloodlightsOn != null)
        {
            enabled = (bool)_tlanFloodlightsOn.GetValue(null, null);
            return true;
        }

        float hours = _tlanEffectiveHours != null
            ? (float)_tlanEffectiveHours.Invoke(null, null)
            : string.Equals(config.timeSource, "Manual", StringComparison.OrdinalIgnoreCase)
                ? config.manualHour : (float)DateTime.Now.TimeOfDay.TotalHours;
        float elevation = _tlanSunHeight != null
            ? Mathf.Asin(Mathf.Clamp((float)_tlanSunHeight.Invoke(null, new object[] { hours }), -1f, 1f)) * Mathf.Rad2Deg
            : SydneyLightingSchedule.SunElevation(hours);
        float threshold = SydneyLightingSchedule.NormalizeThreshold(ReadTlanLightingSetting("FloodlightOnElevationDeg", config.floodlightOnElevationDeg));
        float hysteresis = ReadTlanLightingSetting("FloodlightHysteresisDeg", config.floodlightHysteresisDeg);
        enabled = SydneyLightingSchedule.ShouldEnable(elevation, threshold, hysteresis, _fallbackFloodlightsOn);
        _fallbackFloodlightsOn = enabled;
        return true;
    }

    private static T ReadTlanLightingSetting<T>(string name, T fallback)
    {
        return _tlanLightingSettings.TryGetValue(name, out PropertyInfo property) && property != null
            ? (T)property.GetValue(null, null) : fallback;
    }

    private static void AfterFloodlightThresholdRead(ref float __result)
    {
        if (!IsOplArenaEnabled()) return;
        float threshold = SydneyLightingSchedule.NormalizeThreshold(__result);
        if (threshold != __result && !_legacyThresholdLogged)
        {
            Debug.Log("[SydneyTLANArena] Using the 3-degree twilight threshold in place of the legacy all-day floodlight setting; TLAN's natural daytime sun and night shadows remain active.");
            _legacyThresholdLogged = true;
        }
        __result = threshold;
    }

    internal static bool IsSydneySkyRenderer(Renderer renderer)
    {
        string objectName = renderer.gameObject.name;
        if (IsSkyName(objectName))
        {
            return true;
        }

        Material[] materials = renderer.sharedMaterials;
        for (int i = 0; i < materials.Length; i++)
        {
            Material material = materials[i];
            if (material != null && IsSkyName(material.name))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSkyName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        string normalized = name.Replace(" (Instance)", string.Empty).Trim();
        return string.Equals(normalized, "Sky", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, "env_Sky", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LoadSydneyPrefab()
    {
        if (_sydneyPrefab != null && _sydneyBundle != null)
        {
            return true;
        }

        string bundlePath = GetSydneyBundlePath();
        if (!File.Exists(bundlePath))
        {
            Debug.LogError("[SydneyTLANArena] Sydney asset bundle was not found at " + bundlePath);
            return false;
        }

        _sydneyBundle = AssetBundle.LoadFromFile(bundlePath);
        if (_sydneyBundle == null)
        {
            Debug.LogError("[SydneyTLANArena] Unity could not load the Sydney asset bundle.");
            return false;
        }

        string[] assetNames = _sydneyBundle.GetAllAssetNames();
        string prefabPath = null;
        for (int i = 0; i < assetNames.Length; i++)
        {
            string assetName = assetNames[i];
            if (string.Equals(assetName, "assets/oplsydney/arena.prefab", StringComparison.OrdinalIgnoreCase) ||
                (assetName.EndsWith("/arena.prefab", StringComparison.OrdinalIgnoreCase) && prefabPath == null))
            {
                prefabPath = assetName;
                if (string.Equals(assetName, "assets/oplsydney/arena.prefab", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }
        }

        if (prefabPath == null)
        {
            Debug.LogError("[SydneyTLANArena] The Sydney asset bundle does not contain Arena.prefab.");
            return false;
        }

        _sydneyPrefab = _sydneyBundle.LoadAsset<GameObject>(prefabPath);
        if (_sydneyPrefab == null)
        {
            Debug.LogError("[SydneyTLANArena] Could not load Sydney Arena.prefab from the asset bundle.");
            return false;
        }

        Debug.Log("[SydneyTLANArena] Loaded Sydney arena prefab from " + bundlePath);
        return true;
    }

    private static string GetSydneyBundlePath()
    {
        string pluginDirectory = Path.GetDirectoryName(typeof(TlanSydneyAdapter).Assembly.Location);
        return Path.Combine(pluginDirectory, "AssetBundles", "oplsydney");
    }

    public static void Shutdown()
    {
        ClearMenuPreview();

        if (_harmony != null)
        {
            _harmony.UnpatchSelf();
        }

        _patchInstalled = false;
        _arenaPrefabProperty = null;
        _bundleFolderProperty = null;
        _arenaRootProperty = null;
        _adapterConfig = null;
        _runtimeLightingConfig = null;
        _tlanEffectiveHours = null;
        _tlanSunHeight = null;
        _tlanFloodlightsOn = null;
        _tlanLightingSettings.Clear();
        _fallbackFloodlightsOn = null;
        _legacyThresholdLogged = false;
        _sydneyPrefab = null;
        var settings = CompanionUI.View<UISettings>()?.View;
        (settings?.Q<VisualElement>("SydneyTLANArenaOplToggleRow") ??
            settings?.Q<VisualElement>("SydneyTLANArenaOplToggle"))?.RemoveFromHierarchy();
        settings?.Q<VisualElement>("SydneyTLANArenaFieldIlluminationRow")?.RemoveFromHierarchy();
        settings?.Q<VisualElement>("SydneyTLANArenaGoalLightIntensityRow")?.RemoveFromHierarchy();
        settings?.Q<VisualElement>("SydneyTLANArenaGoalHousingGlowRow")?.RemoveFromHierarchy();
        settings?.Q<VisualElement>("SydneyTLANArenaGoalRotationSpeedRow")?.RemoveFromHierarchy();
        _settingsToggleAdded = false;
        _settingsPatchInstalled = false;

        if (_sydneyBundle != null)
        {
            _sydneyBundle.Unload(false);
            _sydneyBundle = null;
        }
    }
}

internal sealed class SydneyAdapterConfig
{
    public const float MinSirenIntensity = 1f;
    public const float MaxSirenIntensity = 10f;
    public const float DefaultSirenBeamIntensity = 4f;
    public const float DefaultSirenHousingGlow = 10f;

    public bool oplArenaEnabled = true;
    public float floodlightIntensityMultiplier = 1f;
    public float floodlightIntensityMax = 500f;
    public float floodlightEmissionMultiplier = 3f;
    public float floodlightReflectionMultiplier = 1f;
    // Retained for older config files. Shadows now use TLAN's main directional
    // sun/night key, which is the shadow path supported by the game build.
    public bool floodlightShadows = false;
    public bool stickShadows = true;
    public float floodlightFieldIlluminationMultiplier = 9f;
    public int floodlightIntensityScaleVersion = 3;
    public float goalSirenIntensityMultiplier = DefaultSirenBeamIntensity;
    public int goalSirenIntensityScaleVersion = 1;
    public float goalSirenHousingGlowMultiplier = DefaultSirenHousingGlow;
    public bool iceReflectionFilter = true;
    public bool overheadNettingEnabled = false;
}

internal sealed class TlanMenuRenderConfig
{
    public float manualHour = 0f;
    public string timeSource = "Manual";
    public float sunIntensityScale = 1.4566f;
    public bool floodlightsEnabled = true;
    public float floodlightIntensity = 401.7f;
    public float floodlightOffIntensity = 0f;
    public bool floodlightColorEnabled = true;
    public Color floodlightColor = new Color(1f, 0.7725f, 0.5608f, 1f);
    public bool bloomEnabled = true;
    public float bloomThreshold = 1f;
    public float bloomIntensity = 1.12f;
    public float bloomScatter = 0.7f;
    public string toneMapping = "neutral";
    public float toneMappingExposure = 0.35f;
    public float toneMappingContrast = 10f;
    public bool fogEnabled = true;
    public float fogNightStart = 50f;
    public float fogNightEnd = 200f;
    public float fogDayStart = 400f;
    public float fogDayEnd = 1400f;
    public float floodlightOnElevationDeg = 3f;
    public float floodlightHysteresisDeg = 2f;
    public Color fogNightColor = new Color(0.1f, 0.13f, 0.2f, 1f);
    public Color fogDayColor = new Color(0.68f, 0.74f, 0.82f, 1f);

    public float GetNightFactor()
    {
        float hour = manualHour;
        while (hour < 0f)
        {
            hour += 24f;
        }
        while (hour >= 24f)
        {
            hour -= 24f;
        }

        if (hour >= 6f && hour < 18f)
        {
            return 0f;
        }
        if (hour >= 5f && hour < 6f)
        {
            return 1f - (hour - 5f);
        }
        if (hour >= 18f && hour < 19f)
        {
            return hour - 18f;
        }
        return 1f;
    }

    public float GetEffectiveFloodlightIntensity(SydneyAdapterConfig adapterConfig)
    {
        if (!floodlightsEnabled)
        {
            return Mathf.Max(0f, floodlightOffIntensity);
        }

        float baseIntensity = Mathf.Max(0f, floodlightIntensity);
        float multiplier = adapterConfig == null ? 1f : Mathf.Max(0f, adapterConfig.floodlightIntensityMultiplier);
        float maximum = adapterConfig == null ? 500f : Mathf.Max(1f, adapterConfig.floodlightIntensityMax);
        return Mathf.Clamp(baseIntensity * multiplier, 0f, maximum);
    }
}

internal sealed class SydneyMenuBackdropMarker : MonoBehaviour
{
}

internal sealed class SydneyMenuPostProcessingMarker : MonoBehaviour
{
    private UnityEngine.Object _profile;

    public void Initialize(UnityEngine.Object profile)
    {
        _profile = profile;
    }

    private void OnDestroy()
    {
        if (_profile != null)
        {
            UnityEngine.Object.Destroy(_profile);
            _profile = null;
        }
    }
}

internal sealed class SydneyMenuBakedReflection : MonoBehaviour
{
    private const int MaskSize = 64;
    private const float IceHalfWidth = 30f;
    private const float IceHalfLength = 42f;
    private const float CookieHalfWidth = 0.82f;
    private const float CookieHalfHeight = 0.61f;
    private const float CookieFeather = 0.055f;
    private static readonly Vector3[] FloodlightPositions =
    {
        new Vector3(-48.22f, 42f, -71.46f),
        new Vector3(-48.22f, 42f, 71.46f),
        new Vector3(48.22f, 42f, -71.46f),
        new Vector3(48.22f, 42f, 71.46f)
    };
    private static readonly Vector3[] FloodlightDirections =
    {
        new Vector3(0.7071f, 0f, 0.7071f),
        new Vector3(0.7071f, 0f, -0.7071f),
        new Vector3(-0.7071f, 0f, 0.7071f),
        new Vector3(-0.7071f, 0f, -0.7071f)
    };
    private Material _material;
    private Texture2D _maskTexture;
    private Mesh _mesh;

    public void Initialize(float intensity, float reflectionMultiplier, Color reflectionColour)
    {
        CreateReflectionLayer(intensity, reflectionMultiplier, reflectionColour);
    }

    private void CreateReflectionLayer(float intensity, float reflectionMultiplier, Color reflectionColour)
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Transparent");
        if (shader == null)
        {
            Debug.LogWarning("[SydneyTLANArena] No unlit shader was found; baked locker-room floodlight reflections are unavailable.");
            return;
        }

        _maskTexture = new Texture2D(MaskSize, MaskSize, TextureFormat.RGBA32, false, true)
        {
            name = "Sydney Menu Baked Floodlight Reflection Mask (Runtime)",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.HideAndDontSave
        };

        Color[] pixels = new Color[MaskSize * MaskSize];
        for (int y = 0; y < MaskSize; y++)
        {
            float z = Mathf.Lerp(-IceHalfLength, IceHalfLength, (y + 0.5f) / MaskSize);
            for (int x = 0; x < MaskSize; x++)
            {
                float xPosition = Mathf.Lerp(-IceHalfWidth, IceHalfWidth, (x + 0.5f) / MaskSize);
                float mask = 0f;
                Vector3 target = new Vector3(xPosition, 0.025f, z);
                for (int lightIndex = 0; lightIndex < FloodlightPositions.Length; lightIndex++)
                {
                    Vector3 source = FloodlightPositions[lightIndex];
                    Vector3 direction = FloodlightDirections[lightIndex].normalized;
                    Vector3 ray = target - source;
                    float distance = ray.magnitude;
                    if (distance < 0.1f)
                    {
                        continue;
                    }

                    Vector3 rayDirection = ray / distance;
                    float coneLimit = Mathf.Cos(95f * 0.5f * Mathf.Deg2Rad);
                    if (Vector3.Dot(rayDirection, direction) < coneLimit)
                    {
                        continue;
                    }

                    float depth = Vector3.Dot(ray, direction);
                    if (depth <= 0.1f)
                    {
                        continue;
                    }

                    Vector3 right = Vector3.Cross(Vector3.up, direction).normalized;
                    float cookieScale = Mathf.Tan(95f * 0.5f * Mathf.Deg2Rad);
                    float cookieX = Vector3.Dot(ray, right) / depth / cookieScale;
                    float cookieY = Vector3.Dot(ray, Vector3.up) / depth / cookieScale;
                    float distanceToEdge = Mathf.Min(CookieHalfWidth - Mathf.Abs(cookieX), CookieHalfHeight - Mathf.Abs(cookieY));
                    float lightMask = Mathf.Clamp01(distanceToEdge / CookieFeather);
                    mask = Mathf.Max(mask, lightMask);
                }

                pixels[y * MaskSize + x] = new Color(mask, mask, mask, mask);
            }
        }

        _maskTexture.SetPixels(pixels);
        _maskTexture.Apply(false, true);

        float normalizedIntensity = Mathf.Clamp01(intensity / 500f);
        float strength = Mathf.Lerp(0.05f, 1.25f, normalizedIntensity) * Mathf.Clamp(reflectionMultiplier, 0f, 5f) * 0.65f;
        Color colour = new Color(reflectionColour.r * strength, reflectionColour.g * strength, reflectionColour.b * strength, 1f);
        _material = new Material(shader)
        {
            name = "Sydney Menu Baked Floodlight Reflection (Runtime)",
            renderQueue = 3000
        };
        _material.SetTexture("_BaseMap", _maskTexture);
        _material.SetTexture("_MainTex", _maskTexture);
        _material.SetColor("_BaseColor", colour);
        if (_material.HasProperty("_Color"))
        {
            _material.SetColor("_Color", colour);
        }
        _material.SetInt("_Cull", 0);
        if (_material.HasProperty("_Surface"))
        {
            _material.SetFloat("_Surface", 1f);
        }
        if (_material.HasProperty("_Blend"))
        {
            _material.SetFloat("_Blend", 2f);
        }
        if (_material.HasProperty("_SrcBlend"))
        {
            _material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
        }
        if (_material.HasProperty("_DstBlend"))
        {
            _material.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One);
        }
        if (_material.HasProperty("_ZWrite"))
        {
            _material.SetFloat("_ZWrite", 0f);
        }

        GameObject reflectionObject = new GameObject("Sydney Menu Baked Floodlight Reflection");
        reflectionObject.transform.SetParent(transform, false);
        MeshFilter meshFilter = reflectionObject.AddComponent<MeshFilter>();
        MeshRenderer meshRenderer = reflectionObject.AddComponent<MeshRenderer>();
        _mesh = new Mesh { name = "Sydney Menu Baked Floodlight Reflection Plane (Runtime)" };
        _mesh.vertices = new[]
        {
            new Vector3(-IceHalfWidth, 0.025f, -IceHalfLength),
            new Vector3(-IceHalfWidth, 0.025f, IceHalfLength),
            new Vector3(IceHalfWidth, 0.025f, IceHalfLength),
            new Vector3(IceHalfWidth, 0.025f, -IceHalfLength)
        };
        _mesh.uv = new[]
        {
            new Vector2(0f, 0f),
            new Vector2(0f, 1f),
            new Vector2(1f, 1f),
            new Vector2(1f, 0f)
        };
        _mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        _mesh.RecalculateNormals();
        meshFilter.sharedMesh = _mesh;
        meshRenderer.sharedMaterial = _material;
        meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        meshRenderer.receiveShadows = false;
        Debug.Log("[SydneyTLANArena] Created softened neutral rectangular floodlight reflection snapshot for the locker-room ice (64x64, menu-only).");
    }

    private void OnDestroy()
    {
        if (_material != null)
        {
            UnityEngine.Object.Destroy(_material);
        }
        if (_maskTexture != null)
        {
            UnityEngine.Object.Destroy(_maskTexture);
        }
        if (_mesh != null)
        {
            UnityEngine.Object.Destroy(_mesh);
        }
    }
}

internal sealed class SydneyIceReflectionFilterMarker : MonoBehaviour
{
}

internal sealed class SydneyFloodlightIntensity : MonoBehaviour
{
    private const float StatePollInterval = 0.1f;
    private Light[] _lights;
    private Light[] _nativeFloodlights;
    private float[] _baseIntensities;
    private float[] _lastAppliedIntensities;
    private bool[] _lastAppliedEnabled;
    private Color[] _lastAppliedColours;
    private float _multiplier;
    private float _maximum;
    private float _fallbackBaseIntensity;
    private int _renderingLayerMask = -1;
    private int _cullingMask = ~0;
    private bool _shadowsEnabled = true;
    private GameObject _arenaRoot;
    private float _nextStatePoll;
    private bool _disabledStateApplied;
    private bool _externalRuntimeControlObserved;
    private bool _externalRuntimeLightsOn;
    private float _externalRuntimeIntensity;
    private Color _externalRuntimeColour = Color.white;
    private bool _externalControlLogged;

    public void Initialize(Light[] lights, float multiplier, float maximum, Light[] nativeFloodlights, float fallbackBaseIntensity, GameObject arenaRoot)
    {
        _lights = lights;
        _nativeFloodlights = nativeFloodlights;
        _multiplier = multiplier;
        _maximum = maximum;
        _fallbackBaseIntensity = Mathf.Max(0f, fallbackBaseIntensity);
        _arenaRoot = arenaRoot;
        _baseIntensities = new float[lights.Length];
        _lastAppliedIntensities = new float[lights.Length];
        _lastAppliedEnabled = new bool[lights.Length];
        _lastAppliedColours = new Color[lights.Length];
        for (int i = 0; i < lights.Length; i++)
        {
            float actualIntensity = lights[i] == null ? 0f : lights[i].intensity;
            _baseIntensities[i] = actualIntensity;
            if (_baseIntensities[i] <= 0f && (_nativeFloodlights == null || _nativeFloodlights.Length == 0))
            {
                _baseIntensities[i] = _fallbackBaseIntensity;
            }
            _lastAppliedIntensities[i] = actualIntensity;
            _lastAppliedEnabled[i] = lights[i] != null && lights[i].enabled;
            _lastAppliedColours[i] = lights[i] == null ? Color.white : lights[i].color;
        }
    }

    public void SetRenderingLayerMask(int renderingLayerMask)
    {
        _renderingLayerMask = renderingLayerMask;
        if (_lights == null)
        {
            return;
        }

        for (int i = 0; i < _lights.Length; i++)
        {
            if (_lights[i] != null)
            {
                _lights[i].renderingLayerMask = _renderingLayerMask;
            }
        }
    }

    public void SetCullingMask(int mask)
    {
        _cullingMask = mask;
    }

    public void SetShadowsEnabled(bool enabled)
    {
        _shadowsEnabled = enabled;
    }

    public void ConfigurePreview(float multiplier, float maximum, float baseIntensity)
    {
        _multiplier = Mathf.Max(0f, multiplier);
        _maximum = Mathf.Max(1f, maximum);
        _shadowsEnabled = false;
        if (_lights == null)
        {
            return;
        }

        for (int i = 0; i < _lights.Length; i++)
        {
            _baseIntensities[i] = baseIntensity;
            _lastAppliedIntensities[i] = 0f;
            if (_lights[i] != null)
            {
                _lights[i].intensity = 0f;
            }
        }
    }

    private void LateUpdate()
    {
        if (_lights == null)
        {
            return;
        }

        // TLAN can rewrite these masks when an F4 slider changes. Repair only
        // the cheap culling state every frame so the crowd never gets a flash.
        for (int i = 0; i < _lights.Length; i++)
        {
            if (_lights[i] != null && _lights[i].cullingMask != _cullingMask) _lights[i].cullingMask = _cullingMask;
        }

        if (Time.unscaledTime < _nextStatePoll)
        {
            return;
        }
        _nextStatePoll = Time.unscaledTime + StatePollInterval;

        if (!TlanSydneyAdapter.IsOplArenaEnabled())
        {
            if (_disabledStateApplied)
            {
                return;
            }
            for (int i = 0; i < _lights.Length; i++)
            {
                if (_lights[i] != null)
                {
                    _lights[i].intensity = 0f;
                    _lights[i].enabled = false;
                    _lastAppliedIntensities[i] = 0f;
                    _lastAppliedEnabled[i] = false;
                    _lastAppliedColours[i] = _lights[i].color;
                }
            }
            _disabledStateApplied = true;
            return;
        }
        _disabledStateApplied = false;

        bool nativeLightsAvailable = _nativeFloodlights != null && _nativeFloodlights.Length > 0;
        bool nativeLightsOn = false;
        float nativeIntensity = 0f;
        Color nativeColor = Color.white;
        if (nativeLightsAvailable)
        {
            for (int i = 0; i < _nativeFloodlights.Length; i++)
            {
                Light nativeLight = _nativeFloodlights[i];
                if (nativeLight == null || !nativeLight.enabled || nativeLight.intensity <= 0.01f)
                {
                    continue;
                }

                nativeLightsOn = true;
                if (nativeLight.intensity > nativeIntensity)
                {
                    nativeIntensity = nativeLight.intensity;
                    nativeColor = nativeLight.color;
                }
            }
        }

        if (!nativeLightsAvailable)
        {
            bool runtimeStateChangedExternally = false;
            bool observedOn = false;
            float observedIntensity = 0f;
            Color observedColour = _externalRuntimeColour;
            for (int i = 0; i < _lights.Length; i++)
            {
                Light runtimeLight = _lights[i];
                if (runtimeLight == null)
                {
                    continue;
                }

                if (Mathf.Abs(runtimeLight.intensity - _lastAppliedIntensities[i]) > 0.01f ||
                    runtimeLight.enabled != _lastAppliedEnabled[i] ||
                    !Approximately(runtimeLight.color, _lastAppliedColours[i]))
                {
                    runtimeStateChangedExternally = true;
                }

                observedColour = runtimeLight.color;
                if (runtimeLight.enabled && runtimeLight.intensity > 0.01f)
                {
                    observedOn = true;
                    if (runtimeLight.intensity > observedIntensity)
                    {
                        observedIntensity = runtimeLight.intensity;
                        observedColour = runtimeLight.color;
                    }
                }
            }

            if (runtimeStateChangedExternally)
            {
                _externalRuntimeControlObserved = true;
                _externalRuntimeLightsOn = observedOn;
                _externalRuntimeIntensity = observedIntensity;
                _externalRuntimeColour = observedColour;
                if (!_externalControlLogged)
                {
                    Debug.Log("[SydneyTLANArena] TLAN is controlling the Companion runtime floodlights directly; native intensity, colour, and on/off state now take priority over the independent fallback.");
                    _externalControlLogged = true;
                }
            }
        }

        bool independentStateAvailable = TlanSydneyAdapter.TryGetIndependentFloodlightState(
            _arenaRoot,
            out bool independentLightsOn,
            out float independentIntensity,
            out Color independentColor);

        if (!nativeLightsAvailable && _externalRuntimeControlObserved)
        {
            nativeLightsOn = _externalRuntimeLightsOn;
            nativeIntensity = _externalRuntimeIntensity;
            nativeColor = _externalRuntimeColour;
        }
        // If neither authored Sydney lights nor direct TLAN writes are
        // available, Companion owns the equivalent day/night decision.
        else if (!nativeLightsAvailable && independentStateAvailable)
        {
            nativeLightsOn = independentLightsOn;
            nativeIntensity = independentLightsOn ? independentIntensity : 0f;
            nativeColor = independentColor;
        }

        // The live TLAN state is authoritative even after TLAN has written
        // directly to these lights. In particular, stale external writes must
        // not leave Companion's illumination enabled during daylight.
        if (independentStateAvailable)
        {
            nativeLightsOn = independentLightsOn;
            nativeIntensity = independentLightsOn ? independentIntensity : 0f;
            nativeColor = independentColor;
        }

        for (int i = 0; i < _lights.Length; i++)
        {
            Light light = _lights[i];
            if (light == null)
            {
                continue;
            }

            if (nativeLightsAvailable || _externalRuntimeControlObserved || independentStateAvailable)
            {
                _baseIntensities[i] = nativeLightsOn ? nativeIntensity : 0f;
                if (!Approximately(light.color, nativeColor))
                {
                    light.color = nativeColor;
                }
            }
            else if (Mathf.Abs(light.intensity - _lastAppliedIntensities[i]) > 0.01f)
            {
                _baseIntensities[i] = light.intensity;
            }

            float scaledIntensity = Mathf.Clamp(_baseIntensities[i] * _multiplier, 0f, _maximum);
            bool shouldBeEnabled = scaledIntensity > 0.01f;
            LightShadows desiredShadows = _shadowsEnabled ? LightShadows.Soft : LightShadows.None;
            float desiredShadowStrength = _shadowsEnabled ? 0.85f : 0f;
            if (Mathf.Abs(light.intensity - scaledIntensity) > 0.01f)
            {
                light.intensity = scaledIntensity;
            }
            if (light.enabled != shouldBeEnabled)
            {
                light.enabled = shouldBeEnabled;
            }
            if (light.cullingMask != _cullingMask)
            {
                light.cullingMask = _cullingMask;
            }
            if (light.renderingLayerMask != _renderingLayerMask)
            {
                light.renderingLayerMask = _renderingLayerMask;
            }
            if (light.shadows != desiredShadows)
            {
                light.shadows = desiredShadows;
            }
            if (Mathf.Abs(light.shadowStrength - desiredShadowStrength) > 0.001f)
            {
                light.shadowStrength = desiredShadowStrength;
            }
            if (light.range < 220f)
            {
                light.range = 220f;
            }
            _lastAppliedIntensities[i] = scaledIntensity;
            _lastAppliedEnabled[i] = shouldBeEnabled;
            _lastAppliedColours[i] = light.color;
        }
    }

    private static bool Approximately(Color left, Color right)
    {
        return Mathf.Abs(left.r - right.r) < 0.001f &&
               Mathf.Abs(left.g - right.g) < 0.001f &&
               Mathf.Abs(left.b - right.b) < 0.001f &&
               Mathf.Abs(left.a - right.a) < 0.001f;
    }
}

internal sealed class SydneyFloodlightFieldIllumination : MonoBehaviour
{
    private const float StatePollInterval = 0.1f;
    private const uint FieldIlluminationRenderingLayer = 1u << 2;
    private Light[] _sourceLights;
    private Light[] _fieldLights;
    private float _multiplier;
    private GameObject _arenaRoot;
    private float _nextStatePoll;

    public void Initialize(
        Light[] sourceLights,
        Vector3[] positions,
        Texture2D cookie,
        float multiplier,
        GameObject arenaRoot)
    {
        _sourceLights = sourceLights ?? new Light[0];
        _multiplier = Mathf.Clamp(multiplier, 0f, 20f);
        _arenaRoot = arenaRoot;
        int lightCount = positions == null ? 0 : positions.Length;
        _fieldLights = new Light[lightCount];
        for (int i = 0; i < lightCount; i++)
        {
            GameObject lightRoot = new GameObject("SydneyFieldFloodlight_" + i);
            lightRoot.transform.SetParent(transform, false);
            lightRoot.transform.localPosition = positions[i];
            // Aim into the mast's quadrant of the rink. Horizontal fixture
            // normals miss the nearby corner; a downward aim gives each
            // corner a strong local beam with overlap toward centre ice.
            Vector3 target = new Vector3(Mathf.Sign(positions[i].x) * 10f, 0f, Mathf.Sign(positions[i].z) * 16f);
            Vector3 direction = (target - positions[i]).normalized;
            lightRoot.transform.localRotation = Quaternion.LookRotation(direction, Vector3.up);

            Light light = lightRoot.AddComponent<Light>();
            light.type = LightType.Spot;
            light.range = 220f;
            light.spotAngle = 95f;
            light.innerSpotAngle = 75f;
            light.cookie = cookie;
            light.cullingMask = ~0;
            light.renderingLayerMask = (int)FieldIlluminationRenderingLayer;
            light.renderMode = LightRenderMode.ForcePixel;
            light.enabled = false;
            _fieldLights[i] = light;
        }

        UpdateFieldLights();
        Debug.Log("[SydneyTLANArena] Created " + lightCount +
                  " adjustable floodlight field lights for the ice and rink boards.");
    }

    public void SetMultiplier(float multiplier)
    {
        _multiplier = Mathf.Clamp(multiplier, 0f, 20f);
        _nextStatePoll = 0f;
    }

    private void LateUpdate()
    {
        if (Time.unscaledTime >= _nextStatePoll)
        {
            _nextStatePoll = Time.unscaledTime + StatePollInterval;
            UpdateFieldLights();
        }
    }

    private void UpdateFieldLights()
    {
        if (_fieldLights == null)
        {
            return;
        }

        bool sourceOn = false;
        float sourceIntensity = 0f;
        Color sourceColour = Color.white;
        for (int i = 0; i < _sourceLights.Length; i++)
        {
            Light source = _sourceLights[i];
            if (source == null || !source.enabled || source.intensity <= 0.01f)
            {
                continue;
            }

            sourceOn = true;
            if (source.intensity > sourceIntensity)
            {
                sourceIntensity = source.intensity;
                sourceColour = source.color;
            }
        }

        bool tlanFloodlightsOn = TlanSydneyAdapter.IsOplArenaEnabled();
        if (tlanFloodlightsOn && TlanSydneyAdapter.TryGetIndependentFloodlightState(
                _arenaRoot,
                out bool scheduledFloodlightsOn,
                out _,
                out _))
        {
            tlanFloodlightsOn = scheduledFloodlightsOn;
        }
        if (!tlanFloodlightsOn)
        {
            sourceOn = false;
        }

        float fieldIntensity = sourceOn ? sourceIntensity * _multiplier : 0f;
        for (int i = 0; i < _fieldLights.Length; i++)
        {
            Light fieldLight = _fieldLights[i];
            if (fieldLight == null)
            {
                continue;
            }

            fieldLight.intensity = fieldIntensity;
            fieldLight.color = sourceColour;
            fieldLight.enabled = fieldIntensity > 0.01f;
            fieldLight.renderingLayerMask = (int)FieldIlluminationRenderingLayer;
            // The main directional light (TLAN sun/night key) owns shadows.
            // Field beams contribute illumination only. Fixed stick shadows
            // are rendered separately by SydneyStickShadows.
            fieldLight.shadows = LightShadows.None;
            fieldLight.shadowStrength = 0f;
        }
    }

}

internal sealed class SydneyIceReflectionContribution : MonoBehaviour
{
    private const int MaskSize = 64;
    private const int BakeRowsPerFrame = 4;
    private const float StatePollInterval = 0.1f;
    private const float IceHalfWidth = 30f;
    private const float IceHalfLength = 42f;
    private const float CookieHalfWidth = 0.82f;
    private const float CookieHalfHeight = 0.61f;
    // A wider edge keeps the custom ice contribution from reading as a hard
    // rectangular patch when the actual floodlights are excluded from the ice
    // rendering layer.
    private const float CookieFeather = 0.075f;
    private Light[] _lights;
    private float _maximumIntensity;
    private float _reflectionMultiplier;
    private Material _material;
    private Texture2D _maskTexture;
    private static Color[] _cachedMaskPixels;
    private float _nextStatePoll;
    private Color _lastAppliedColour;
    private bool _hasAppliedColour;
    private bool _hasLegacyColourProperty;

    public void Initialize(Light[] lights, float maximumIntensity, float reflectionMultiplier)
    {
        _lights = lights;
        _maximumIntensity = Mathf.Max(1f, maximumIntensity);
        _reflectionMultiplier = Mathf.Clamp(reflectionMultiplier, 0f, 5f);
        CreateReflectionLayer();
    }

    public void ConfigurePreview(float maximumIntensity)
    {
        _maximumIntensity = Mathf.Max(1f, maximumIntensity);
    }

    private void LateUpdate()
    {
        if (_material == null || _lights == null)
        {
            return;
        }

        if (Time.unscaledTime < _nextStatePoll)
        {
            return;
        }
        _nextStatePoll = Time.unscaledTime + StatePollInterval;

        if (!TlanSydneyAdapter.IsOplArenaEnabled())
        {
            ApplyReflectionColour(Color.black);
            return;
        }

        bool on = false;
        float intensity = 0f;
        Color colour = Color.white;
        for (int i = 0; i < _lights.Length; i++)
        {
            Light light = _lights[i];
            if (light == null || light.intensity <= 0f)
            {
                continue;
            }

            on = true;
            intensity = Mathf.Max(intensity, light.intensity);
            colour = light.color;
        }

        float normalizedIntensity = Mathf.Clamp01(intensity / _maximumIntensity);
        float nightLightCurve = Mathf.SmoothStep(0f, 1f, normalizedIntensity);
        // Keep the ice visibly lit at night without tying its brightness to
        // the very high HDR values used by the physical spotlights.
        float strength = on ? Mathf.Lerp(0.04f, 2f, nightLightCurve) * _reflectionMultiplier : 0f;
        ApplyReflectionColour(new Color(colour.r * strength, colour.g * strength, colour.b * strength, 1f));
    }

    private void ApplyReflectionColour(Color colour)
    {
        if (_hasAppliedColour && Approximately(_lastAppliedColour, colour))
        {
            return;
        }

        _material.SetColor("_BaseColor", colour);
        if (_hasLegacyColourProperty)
        {
            _material.SetColor("_Color", colour);
        }
        _lastAppliedColour = colour;
        _hasAppliedColour = true;
    }

    private static bool Approximately(Color left, Color right)
    {
        return Mathf.Abs(left.r - right.r) < 0.001f &&
               Mathf.Abs(left.g - right.g) < 0.001f &&
               Mathf.Abs(left.b - right.b) < 0.001f &&
               Mathf.Abs(left.a - right.a) < 0.001f;
    }

    private void CreateReflectionLayer()
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Transparent");
        if (shader == null)
        {
            Debug.LogWarning("[SydneyTLANArena] No unlit shader was found; custom floodlight ice reflections are unavailable.");
            return;
        }

        _maskTexture = new Texture2D(MaskSize, MaskSize, TextureFormat.RGBA32, false, true)
        {
            name = "Sydney Floodlight Ice Reflection Mask (Runtime)",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.HideAndDontSave
        };

        _material = new Material(shader)
        {
            name = "Sydney Floodlight Ice Reflection Contribution (Runtime)",
            renderQueue = 3000
        };
        _material.SetTexture("_BaseMap", _maskTexture);
        _material.SetTexture("_MainTex", _maskTexture);
        _material.SetColor("_BaseColor", Color.black);
        _hasLegacyColourProperty = _material.HasProperty("_Color");
        _material.SetInt("_Cull", 0);
        if (_material.HasProperty("_Surface"))
        {
            _material.SetFloat("_Surface", 1f);
        }
        if (_material.HasProperty("_Blend"))
        {
            _material.SetFloat("_Blend", 2f);
        }
        if (_material.HasProperty("_SrcBlend"))
        {
            _material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
        }
        if (_material.HasProperty("_DstBlend"))
        {
            _material.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One);
        }
        if (_material.HasProperty("_ZWrite"))
        {
            _material.SetFloat("_ZWrite", 0f);
        }

        GameObject reflectionObject = new GameObject("Sydney Floodlight Ice Reflection Contribution");
        reflectionObject.transform.SetParent(transform, false);
        MeshFilter meshFilter = reflectionObject.AddComponent<MeshFilter>();
        MeshRenderer meshRenderer = reflectionObject.AddComponent<MeshRenderer>();
        Mesh mesh = new Mesh { name = "Sydney Floodlight Ice Reflection Plane (Runtime)" };
        mesh.vertices = new[]
        {
            new Vector3(-IceHalfWidth, 0.02f, -IceHalfLength),
            new Vector3(-IceHalfWidth, 0.02f, IceHalfLength),
            new Vector3(IceHalfWidth, 0.02f, IceHalfLength),
            new Vector3(IceHalfWidth, 0.02f, -IceHalfLength)
        };
        mesh.uv = new[]
        {
            new Vector2(0f, 0f),
            new Vector2(0f, 1f),
            new Vector2(1f, 1f),
            new Vector2(1f, 0f)
        };
        mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        mesh.RecalculateNormals();
        meshFilter.sharedMesh = mesh;
        meshRenderer.sharedMaterial = _material;
        meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        meshRenderer.receiveShadows = false;

        if (_cachedMaskPixels != null && _cachedMaskPixels.Length == MaskSize * MaskSize)
        {
            _maskTexture.SetPixels(_cachedMaskPixels);
            _maskTexture.Apply(false, true);
            Debug.Log("[SydneyTLANArena] Reused the cached rectangular floodlight reflection mask.");
        }
        else
        {
            Color[] blankPixels = new Color[MaskSize * MaskSize];
            _maskTexture.SetPixels(blankPixels);
            _maskTexture.Apply(false, false);
            StartCoroutine(BakeReflectionMask(blankPixels));
            Debug.Log("[SydneyTLANArena] Created custom rectangular floodlight reflection contribution; static occlusion mask will bake incrementally.");
        }
    }

    private IEnumerator BakeReflectionMask(Color[] pixels)
    {
        int lightCount = _lights == null ? 0 : _lights.Length;
        bool[] validLights = new bool[lightCount];
        Vector3[] sources = new Vector3[lightCount];
        Vector3[] directions = new Vector3[lightCount];
        Vector3[] rights = new Vector3[lightCount];
        float[] coneLimits = new float[lightCount];
        float[] cookieScales = new float[lightCount];
        for (int lightIndex = 0; lightIndex < lightCount; lightIndex++)
        {
            Light light = _lights[lightIndex];
            if (light == null)
            {
                continue;
            }

            validLights[lightIndex] = true;
            sources[lightIndex] = transform.InverseTransformPoint(light.transform.position);
            directions[lightIndex] = transform.InverseTransformDirection(light.transform.forward).normalized;
            rights[lightIndex] = Vector3.Cross(Vector3.up, directions[lightIndex]).normalized;
            coneLimits[lightIndex] = Mathf.Cos(light.spotAngle * 0.5f * Mathf.Deg2Rad);
            cookieScales[lightIndex] = Mathf.Tan(light.spotAngle * 0.5f * Mathf.Deg2Rad);
        }

        for (int y = 0; y < MaskSize; y++)
        {
            float z = Mathf.Lerp(-IceHalfLength, IceHalfLength, (y + 0.5f) / MaskSize);
            for (int x = 0; x < MaskSize; x++)
            {
                float xPosition = Mathf.Lerp(-IceHalfWidth, IceHalfWidth, (x + 0.5f) / MaskSize);
                float mask = 0f;
                Vector3 target = new Vector3(xPosition, 0f, z);
                for (int lightIndex = 0; lightIndex < lightCount; lightIndex++)
                {
                    if (!validLights[lightIndex])
                    {
                        continue;
                    }

                    Vector3 source = sources[lightIndex];
                    Vector3 direction = directions[lightIndex];
                    Vector3 ray = target - source;
                    float distance = ray.magnitude;
                    if (distance < 0.1f)
                    {
                        continue;
                    }

                    Vector3 rayDirection = ray / distance;
                    float coneDot = Vector3.Dot(rayDirection, direction);
                    if (coneDot < coneLimits[lightIndex])
                    {
                        continue;
                    }

                    float depth = Vector3.Dot(ray, direction);
                    if (depth <= 0.1f)
                    {
                        continue;
                    }

                    float cookieX = Vector3.Dot(ray, rights[lightIndex]) / depth / cookieScales[lightIndex];
                    float cookieY = Vector3.Dot(ray, Vector3.up) / depth / cookieScales[lightIndex];
                    float distanceToEdge = Mathf.Min(CookieHalfWidth - Mathf.Abs(cookieX), CookieHalfHeight - Mathf.Abs(cookieY));
                    float lightMask = Mathf.Clamp01(distanceToEdge / CookieFeather);
                    if (lightMask <= 0f || IsOccluded(source, target))
                    {
                        continue;
                    }

                    mask = Mathf.Clamp01(mask + lightMask);
                }

                pixels[y * MaskSize + x] = new Color(mask, mask, mask, mask);
            }

            if ((y + 1) % BakeRowsPerFrame == 0)
            {
                yield return null;
            }
        }

        _cachedMaskPixels = pixels;
        if (_maskTexture != null)
        {
            _maskTexture.SetPixels(pixels);
            _maskTexture.Apply(false, true);
        }
        Debug.Log("[SydneyTLANArena] Incremental rectangular floodlight reflection mask bake completed and cached.");
    }

    private bool IsOccluded(Vector3 source, Vector3 target)
    {
        Vector3 worldSource = transform.TransformPoint(source);
        Vector3 worldTarget = transform.TransformPoint(target);
        Vector3 ray = worldTarget - worldSource;
        float distance = ray.magnitude;
        if (distance <= 1.1f)
        {
            return false;
        }

        RaycastHit hit;
        if (!Physics.Raycast(worldSource + ray.normalized * 1f, ray.normalized, out hit, distance - 1.05f, ~0, QueryTriggerInteraction.Ignore))
        {
            return false;
        }

        string hitName = hit.collider == null ? string.Empty : hit.collider.gameObject.name;
        if (hitName.IndexOf("Flood_Lamps", StringComparison.OrdinalIgnoreCase) >= 0 && hit.distance < 2f)
        {
            return false;
        }

        return true;
    }

    private void OnDestroy()
    {
        if (_material != null)
        {
            UnityEngine.Object.Destroy(_material);
        }
        if (_maskTexture != null)
        {
            UnityEngine.Object.Destroy(_maskTexture);
        }
    }
}

internal sealed class SydneyLampGlow : MonoBehaviour
{
    private const float StatePollInterval = 0.1f;
    private Renderer _renderer;
    private Light[] _lights;
    private Material _glowMaterial;
    private float _emissionMultiplier = 1f;
    private float _maximumIntensity = 2500f;
    private bool _previewEmission;
    private float _previewIntensity;
    private Color _previewColour = new Color(1f, 0.77f, 0.56f, 1f);
    private float _nextStatePoll;
    private bool _stateDirty = true;
    private bool _lastOn;
    private float _lastIntensity = float.NaN;
    private Color _lastColour;
    private bool _lastOplEnabled = true;

    public void Initialize(Renderer renderer, Light[] lights, float emissionMultiplier, float maximumIntensity)
    {
        _renderer = renderer;
        _lights = lights;
        _emissionMultiplier = Mathf.Clamp(emissionMultiplier, 0.1f, 10f);
        _maximumIntensity = Mathf.Max(1f, maximumIntensity);

        Shader shader = Shader.Find("Universal Render Pipeline/Lit") ??
                        Shader.Find("Universal Render Pipeline/Unlit") ??
                        Shader.Find("Unlit/Color");
        if (shader == null)
        {
            Debug.LogWarning("[SydneyTLANArena] No URP lamp shader was found; Sydney lamp emission is unavailable.");
            return;
        }

        _glowMaterial = new Material(shader)
        {
            name = "Sydney Flood Lamp Mesh Emission (Runtime)",
            renderQueue = 3000
        };
        _glowMaterial.SetInt("_Cull", 0);
        if (_glowMaterial.HasProperty("_BaseColor"))
        {
            _glowMaterial.SetColor("_BaseColor", new Color(0.2f, 0.12f, 0.06f, 1f));
        }
        if (_glowMaterial.HasProperty("_Color"))
        {
            _glowMaterial.SetColor("_Color", new Color(0.2f, 0.12f, 0.06f, 1f));
        }
        if (_glowMaterial.HasProperty("_EmissionColor"))
        {
            _glowMaterial.EnableKeyword("_EMISSION");
            _glowMaterial.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
        }

        _renderer.material = _glowMaterial;
        CreatePanelOverlay();

        Debug.Log("[SydneyTLANArena] Attached visible lamp glow to '" + _renderer.name + "' using shader '" +
                  (_glowMaterial.shader == null ? "none" : _glowMaterial.shader.name) +
                  "' (emission=" + _glowMaterial.HasProperty("_EmissionColor") +
                  ", actualFloodLampMesh=true, explicitQuadPanels=true, panelEmissionSlider=linked).");
        UpdateEmission();
    }

    public void ConfigurePreview(float emissionMultiplier, float maximumIntensity, bool previewEmission)
    {
        ConfigurePreview(emissionMultiplier, maximumIntensity, previewEmission, maximumIntensity, new Color(1f, 0.77f, 0.56f, 1f));
    }

    public void ConfigurePreview(float emissionMultiplier, float maximumIntensity, bool previewEmission, float previewIntensity, Color previewColour)
    {
        _emissionMultiplier = Mathf.Clamp(emissionMultiplier, 0.1f, 10f);
        _maximumIntensity = Mathf.Max(1f, maximumIntensity);
        _previewEmission = previewEmission;
        _previewIntensity = Mathf.Clamp(previewIntensity, 0f, _maximumIntensity);
        _previewColour = previewColour;
        _stateDirty = true;
    }

    private void LateUpdate()
    {
        if (!_stateDirty && Time.unscaledTime < _nextStatePoll)
        {
            return;
        }
        _nextStatePoll = Time.unscaledTime + StatePollInterval;
        UpdateEmission();
    }

    private void UpdateEmission()
    {
        if (_glowMaterial == null || _lights == null)
        {
            return;
        }

        bool oplEnabled = TlanSydneyAdapter.IsOplArenaEnabled();
        if (!oplEnabled)
        {
            if (_lastOplEnabled || _stateDirty)
            {
                SetMaterialColour(_glowMaterial, Color.black);
                SetMaterialColour(_panelOverlayMaterial, Color.black);
            }
            _lastOplEnabled = false;
            _stateDirty = false;
            return;
        }
        if (!_lastOplEnabled)
        {
            _stateDirty = true;
        }
        _lastOplEnabled = true;

        if (!_renderer.enabled)
        {
            _renderer.enabled = true;
        }

        bool on = false;
        Color colour = Color.white;
        float intensity = 0f;
        if (_previewEmission)
        {
            on = _previewIntensity > 0.01f;
            colour = _previewColour;
            intensity = _previewIntensity;
        }
        for (int i = 0; !_previewEmission && i < _lights.Length; i++)
        {
            Light light = _lights[i];
            if (light == null || light.intensity <= 0f)
            {
                continue;
            }

            on = true;
            colour = light.color;
            intensity = Mathf.Max(intensity, light.intensity);
        }

        if (!_stateDirty && _lastOn == on && Mathf.Abs(_lastIntensity - intensity) < 0.01f && Approximately(_lastColour, colour))
        {
            return;
        }

        _lastOn = on;
        _lastIntensity = intensity;
        _lastColour = colour;
        _stateDirty = false;

        if (_glowMaterial.HasProperty("_EmissionColor"))
        {
            float normalizedIntensity = SydneyLightingSchedule.IntensityFraction(intensity);
            float nightLightCurve = normalizedIntensity;
            // Keep the controlled HDR ceiling, but use a linear 0..500 ramp
            // so the TLAN slider no longer flattens or accelerates early.
            float scale = on ? Mathf.Lerp(0f, 1.5f, nightLightCurve) * _emissionMultiplier : 0f;
            _glowMaterial.SetColor("_EmissionColor", new Color(colour.r * scale, colour.g * scale, colour.b * scale, 1f));
        }

        float baseScale = on ? 0.28f * SydneyLightingSchedule.IntensityFraction(intensity) : 0f;
        if (_glowMaterial.HasProperty("_BaseColor"))
        {
            _glowMaterial.SetColor("_BaseColor", on
                ? new Color(colour.r * baseScale, colour.g * baseScale, colour.b * baseScale, 1f)
                : Color.black);
        }
        if (_glowMaterial.HasProperty("_Color"))
        {
            _glowMaterial.SetColor("_Color", on
                ? new Color(colour.r * baseScale, colour.g * baseScale, colour.b * baseScale, 1f)
                : Color.black);
        }

        if (_panelOverlayMaterial != null)
        {
            float normalizedIntensity = SydneyLightingSchedule.IntensityFraction(intensity);
            float nightLightCurve = normalizedIntensity;
            // Keep the measured panel shape, but let it build from zero and
            // stay below the bloom level that caused the spherical halo.
            float panelScale = on ? Mathf.Lerp(0f, 2.25f, nightLightCurve) * _emissionMultiplier : 0f;
            Color panelColour = on
                ? new Color(colour.r * panelScale, colour.g * panelScale, colour.b * panelScale, 1f)
                : Color.black;
            if (_panelOverlayMaterial.HasProperty("_EmissionColor"))
            {
                _panelOverlayMaterial.SetColor("_EmissionColor", panelColour);
            }
            if (_panelOverlayMaterial.HasProperty("_BaseColor"))
            {
                _panelOverlayMaterial.SetColor("_BaseColor", panelColour);
            }
            if (_panelOverlayMaterial.HasProperty("_Color"))
            {
                _panelOverlayMaterial.SetColor("_Color", panelColour);
            }
        }
    }

    private static bool Approximately(Color left, Color right)
    {
        return Mathf.Abs(left.r - right.r) < 0.001f &&
               Mathf.Abs(left.g - right.g) < 0.001f &&
               Mathf.Abs(left.b - right.b) < 0.001f &&
               Mathf.Abs(left.a - right.a) < 0.001f;
    }

    private static void SetMaterialColour(Material material, Color colour)
    {
        if (material == null)
        {
            return;
        }

        if (material.HasProperty("_EmissionColor"))
        {
            material.SetColor("_EmissionColor", colour);
        }
        if (material.HasProperty("_BaseColor"))
        {
            material.SetColor("_BaseColor", colour);
        }
        if (material.HasProperty("_Color"))
        {
            material.SetColor("_Color", colour);
        }
    }

    private Renderer[] _panelOverlayRenderers;
    private Material _panelOverlayMaterial;

    private void CreatePanelOverlay()
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ??
                        Shader.Find("Universal Render Pipeline/Lit") ??
                        Shader.Find("Unlit/Color");
        if (shader == null)
        {
            Debug.LogWarning("[SydneyTLANArena] No panel shader was found; quad floodlight panels are unavailable.");
            return;
        }

        _panelOverlayMaterial = new Material(shader)
        {
            name = "Sydney Flood Lamp Quad Panels (Runtime)",
            renderQueue = 3000
        };
        _panelOverlayMaterial.SetInt("_Cull", 0);
        if (_panelOverlayMaterial.HasProperty("_Surface"))
        {
            _panelOverlayMaterial.SetFloat("_Surface", 1f);
        }
        if (_panelOverlayMaterial.HasProperty("_Blend"))
        {
            _panelOverlayMaterial.SetFloat("_Blend", 2f);
        }
        if (_panelOverlayMaterial.HasProperty("_SrcBlend"))
        {
            _panelOverlayMaterial.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
        }
        if (_panelOverlayMaterial.HasProperty("_DstBlend"))
        {
            _panelOverlayMaterial.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One);
        }
        if (_panelOverlayMaterial.HasProperty("_ZWrite"))
        {
            _panelOverlayMaterial.SetFloat("_ZWrite", 0f);
        }
        if (_panelOverlayMaterial.HasProperty("_EmissionColor"))
        {
            _panelOverlayMaterial.EnableKeyword("_EMISSION");
            _panelOverlayMaterial.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
        }

        Vector3[] positions =
        {
            new Vector3(-48.22f, 42f, -71.46f),
            new Vector3(-48.22f, 42f, 71.46f),
            new Vector3(48.22f, 42f, -71.46f),
            new Vector3(48.22f, 42f, 71.46f)
        };
        Vector3[] directions =
        {
            new Vector3(0.7071f, 0f, 0.7071f),
            new Vector3(0.7071f, 0f, -0.7071f),
            new Vector3(-0.7071f, 0f, 0.7071f),
            new Vector3(-0.7071f, 0f, -0.7071f)
        };

        _panelOverlayRenderers = new Renderer[positions.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            GameObject panelObject = GameObject.CreatePrimitive(PrimitiveType.Quad);
            panelObject.name = "Flood_Lamp_QuadPanel_Runtime_" + i;
            panelObject.transform.SetParent(transform, false);
            panelObject.transform.localPosition = positions[i] + directions[i] * 0.12f;
            panelObject.transform.localRotation = Quaternion.LookRotation(directions[i], Vector3.up);
            panelObject.transform.localScale = new Vector3(4.31f, 3.20f, 1f);

            Component collider = panelObject.GetComponent("MeshCollider");
            if (collider != null)
            {
                UnityEngine.Object.Destroy(collider);
            }

            MeshRenderer meshRenderer = panelObject.GetComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = _panelOverlayMaterial;
            meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            _panelOverlayRenderers[i] = meshRenderer;
        }

        Debug.Log("[SydneyTLANArena] Created 4 Sydney floodlight quad panels using measured lamp dimensions and normals.");
    }
}

internal sealed class SydneyGoalSirenController : MonoBehaviour
{
    private const float SydneyReplayGoalLine = 40f;
    private const float PhasePollInterval = 0.1f;
    private static SydneyGoalSirenController _activeController;
    private readonly List<SydneyGoalSirenUnit> _units = new List<SydneyGoalSirenUnit>();
    private readonly SydneySirenCameraState _sirenCamera = new SydneySirenCameraState();
    private bool _subscribed;
    private bool _gameStateSubscribed;
    private bool _chatSubscribed;
    private bool _manualOverride;
    private bool _manualPeriodLightState;
    private bool _periodLightStateApplied;
    private GamePhase _lastPhase = GamePhase.None;
    private int _lastScoredEnd;
    private int _replayScoredEnd;
    private float _replayGoalProgress;
    private bool _replayGoalApproachSeen;
    private bool _replayGoalBoundsResolved;
    private Bounds _replayGoalMouthBounds;
    private bool _replayGoalTriggered;
    private float _nextPhasePoll;
    private bool _disabledStateApplied;

    public void Initialize(GameObject arenaRoot, float intensityMultiplier, float housingGlowMultiplier)
    {
        if (_subscribed || arenaRoot == null)
        {
            return;
        }

        // Release the old materials before the replacement units capture the
        // source domes, so unloading can restore the actual arena materials.
        if (_activeController != null && !ReferenceEquals(_activeController, this))
        {
            SydneyGoalSirenController previousController = _activeController;
            previousController.enabled = false;
            previousController.Release();
            UnityEngine.Object.Destroy(previousController);
            Debug.Log("[SydneyTLANArena] Replaced the previous goal-light controller after TLAN respawned the arena.");
        }

        Renderer positiveDome = FindRenderer(arenaRoot, "GoalDome_0");
        Renderer negativeDome = FindRenderer(arenaRoot, "GoalDome_1");
        Bounds lightingBounds = GetSirenLightingBounds(arenaRoot);
        if (positiveDome != null)
        {
            _units.Add(new SydneyGoalSirenUnit(positiveDome, GetGoalEnd(positiveDome.transform.position.z), intensityMultiplier, housingGlowMultiplier,
                GetSirenLightRange(positiveDome.transform.position, lightingBounds)));
        }
        if (negativeDome != null)
        {
            _units.Add(new SydneyGoalSirenUnit(negativeDome, GetGoalEnd(negativeDome.transform.position.z), intensityMultiplier, housingGlowMultiplier,
                GetSirenLightRange(negativeDome.transform.position, lightingBounds)));
        }

        if (_units.Count == 0)
        {
            Debug.LogWarning("[SydneyTLANArena] Sydney GoalDome siren meshes were not found; goal sirens are unavailable.");
            return;
        }

        EventManager.Subscribe<GoalScored>(OnGoalScored);
        EventManager.Subscribe<GameStateChanged>(OnGameStateChanged);
        EventManager.Subscribe<ChatCommandReceived>(OnServerChatCommand);
        _subscribed = true;
        _gameStateSubscribed = true;
        _chatSubscribed = true;
        _activeController = this;
        UpdatePhaseState();
        Debug.Log("[SydneyTLANArena] Goal siren trigger attached to " + _units.Count + " Sydney GoalDome mesh(es). Only the scored-at end will flash.");
        Debug.Log("[SydneyTLANArena] Steady green intermission lights installed at " + _units.Count + " goal end(s), fixed at 3x independently of the red siren slider.");
        Debug.Log("[SydneyTLANArena] Warmup test commands: /sirens on|off for red sirens; /periodlight on|off for green lights.");
    }

    public void SetBeamIntensityMultiplier(float intensityMultiplier)
    {
        float clamped = Mathf.Clamp(intensityMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
        for (int i = 0; i < _units.Count; i++)
        {
            _units[i].SetBeamIntensityMultiplier(clamped);
        }
    }

    public void SetHousingGlowMultiplier(float glowMultiplier)
    {
        float clamped = Mathf.Clamp(glowMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
        for (int i = 0; i < _units.Count; i++)
        {
            _units[i].SetHousingGlowMultiplier(clamped);
        }
    }

    private void Update()
    {
        if (!TlanSydneyAdapter.IsOplArenaEnabled())
        {
            if (!_disabledStateApplied)
            {
                for (int i = 0; i < _units.Count; i++)
                {
                    _units[i].SetManualActive(false);
                    _units[i].SetPeriodLightActive(false);
                    _units[i].ClearGoalActive();
                }
                _disabledStateApplied = true;
            }
            return;
        }
        _disabledStateApplied = false;

        if (Time.unscaledTime >= _nextPhasePoll)
        {
            UpdatePhaseState();
            _nextPhasePoll = Time.unscaledTime + PhasePollInterval;
        }

        // Only compare bindings each frame; writes occur solely if another
        // renderer/LOD system replaced them. This retains the proximity fix
        // without reapplying all siren light and material state every frame.
        for (int i = 0; i < _units.Count; i++)
        {
            _units[i].MaintainMaterialBindings();
        }

        if (_lastPhase == GamePhase.Replay)
        {
            UpdateReplayGoalTrigger();
        }

    }

    private void LateUpdate()
    {
        if (!TlanSydneyAdapter.IsOplArenaEnabled())
        {
            _sirenCamera.Restore();
            return;
        }

        // TLAN's arena animation/update path can write child transforms after
        // Update. Apply the rotating beacon transforms late so the scoring
        // siren remains visibly rotating instead of being reset each frame.
        bool active = false;
        for (int i = 0; i < _units.Count; i++) active |= _units[i].NeedsTick;
        Camera camera = _sirenCamera.Prepare(active);
        float deltaTime = Time.unscaledDeltaTime;
        for (int i = 0; i < _units.Count; i++)
        {
            if (_units[i].NeedsTick)
            {
                _units[i].Tick(deltaTime, camera);
            }
        }
    }

    private void UpdatePhaseState()
    {

        GamePhase currentPhase = GlobalStateManager.GameState.Phase;
        if (_lastPhase == GamePhase.Warmup && currentPhase != GamePhase.Warmup &&
            (_manualOverride || _manualPeriodLightState))
        {
            _manualOverride = false;
            _manualPeriodLightState = false;
            for (int i = 0; i < _units.Count; i++)
            {
                _units[i].SetManualActive(false);
            }
            Debug.Log("[SydneyTLANArena] Warmup siren and period-light overrides cleared after leaving warmup.");
        }

        bool periodLightActive = currentPhase == GamePhase.Intermission ||
                                 (currentPhase == GamePhase.Warmup && _manualPeriodLightState);
        if (currentPhase != _lastPhase)
        {
            if (currentPhase == GamePhase.Intermission)
            {
                for (int i = 0; i < _units.Count; i++)
                {
                    _units[i].ClearGoalActive();
                }
            }
            if (currentPhase == GamePhase.Replay)
            {
                _replayScoredEnd = _lastScoredEnd;
                _replayGoalProgress = float.MinValue;
                _replayGoalApproachSeen = false;
                _replayGoalBoundsResolved = false;
                _replayGoalTriggered = false;
                for (int i = 0; i < _units.Count; i++)
                {
                    _units[i].ClearGoalActive();
                }
                Debug.Log("[SydneyTLANArena] Replay started; goal siren cleared until the replay puck reaches the goal.");
            }
            else if (_lastPhase == GamePhase.Replay)
            {
                for (int i = 0; i < _units.Count; i++)
                {
                    _units[i].ClearGoalActive();
                }
                _replayScoredEnd = 0;
                _replayGoalProgress = float.MinValue;
                _replayGoalApproachSeen = false;
                _replayGoalBoundsResolved = false;
                _replayGoalTriggered = false;
            }
        }
        if (periodLightActive != _periodLightStateApplied)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                _units[i].SetPeriodLightActive(periodLightActive);
            }
            _periodLightStateApplied = periodLightActive;
            if (currentPhase == GamePhase.Intermission || _lastPhase == GamePhase.Intermission)
            {
                Debug.Log("[SydneyTLANArena] End-of-period green goal lights " + (periodLightActive ? "enabled for intermission." : "disabled after intermission."));
            }
        }

        _lastPhase = currentPhase;
    }

    private void OnGameStateChanged(GameStateChanged payload)
    {
        GameState state = payload.NewGameState;
        if (state.Phase == GamePhase.Replay && _lastPhase != GamePhase.Replay)
        {
            UpdatePhaseState();
        }
    }

    private void UpdateReplayGoalTrigger()
    {
        if (_replayGoalTriggered || _replayScoredEnd == 0)
        {
            return;
        }

        if (GlobalStateManager.GameState.Phase != GamePhase.Replay)
        {
            return;
        }

        IReadOnlyList<Puck> replayPucks = PuckRegistry.GetReplayPucks();
        bool hasGoalMouthBounds = TryGetReplayGoalMouthBounds(out Bounds goalMouthBounds);
        for (int i = 0; i < replayPucks.Count; i++)
        {
            Puck replayPuck = replayPucks[i];
            if (replayPuck == null)
            {
                continue;
            }

            float progress = _replayScoredEnd > 0
                ? replayPuck.transform.position.z
                : -replayPuck.transform.position.z;
            if (progress > _replayGoalProgress)
            {
                _replayGoalProgress = progress;
            }

            // Ignore a replay whose first visible sample is already at or past
            // the goal. The old threshold-only test could fire on that initial
            // sample, before the replay showed the puck entering the goal.
            if (progress < SydneyReplayGoalLine)
            {
                _replayGoalApproachSeen = true;
                continue;
            }

            // Prefer the actual goal-mouth bounds used by the game. This keeps
            // the light tied to the replay puck entering the goal trigger,
            // rather than to an approximate centre-ice distance. The distance
            // fallback remains for scenes where the goal objects are not ready.
            if (hasGoalMouthBounds)
            {
                if (!_replayGoalApproachSeen || !goalMouthBounds.Contains(replayPuck.transform.position))
                {
                    continue;
                }
            }
            else if (!_replayGoalApproachSeen || progress < SydneyReplayGoalLine)
            {
                continue;
            }

            if (ActivateScoredEnd(_replayScoredEnd))
            {
                _replayGoalTriggered = true;
                Debug.Log("[SydneyTLANArena] Replay puck reached the goal; replay siren activated only at the scored end.");
                return;
            }
        }
    }

    private bool TryGetReplayGoalMouthBounds(out Bounds bounds)
    {
        if (_replayGoalBoundsResolved)
        {
            bounds = _replayGoalMouthBounds;
            return bounds.size.sqrMagnitude > 0.0001f;
        }

        _replayGoalBoundsResolved = true;
        Goal[] goals = UnityEngine.Object.FindObjectsByType<Goal>(FindObjectsSortMode.None);
        for (int i = 0; i < goals.Length; i++)
        {
            if (goals[i] == null)
            {
                continue;
            }

            Bounds candidate = goals[i].MouthBounds;
            if ((_replayScoredEnd > 0 && candidate.center.z > 0f) ||
                (_replayScoredEnd < 0 && candidate.center.z < 0f))
            {
                _replayGoalMouthBounds = candidate;
                break;
            }
        }

        bounds = _replayGoalMouthBounds;
        return bounds.size.sqrMagnitude > 0.0001f;
    }

    public static void TryHandleWarmupCommand(string content)
    {
        if (_activeController != null)
        {
            _activeController.HandleWarmupCommand(content);
        }
    }

    private void OnServerChatCommand(ChatCommandReceived payload)
    {
        HandleWarmupCommand(payload.Command + " " + string.Join(" ", payload.Args));
    }

    private void HandleWarmupCommand(string content)
    {
        if (string.IsNullOrWhiteSpace(content) ||
            GlobalStateManager.GameState.Phase != GamePhase.Warmup)
        {
            return;
        }

        string[] parts = content.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return;
        }

        string command = parts[0].ToLowerInvariant();
        bool isSirenCommand = command == "/sydneysirens" || command == "/tlanlights" || command == "/sirens";
        bool isPeriodCommand = command == "/periodlight" || command == "/sydneyperiod" || command == "/sydneygreen" || command == "/periodlights" || command == "/greenlights";
        if (!isSirenCommand && !isPeriodCommand)
        {
            return;
        }

        string action = parts[1].ToLowerInvariant();
        if (isSirenCommand && action == "on")
        {
            SetManualOverride(true);
        }
        else if (isSirenCommand && action == "off")
        {
            SetManualOverride(false);
        }
        else if (isPeriodCommand && action == "on")
        {
            SetManualPeriodLightState(true);
        }
        else if (isPeriodCommand && action == "off")
        {
            SetManualPeriodLightState(false);
        }
    }

    private void SetManualOverride(bool enabled)
    {
        _manualOverride = enabled;
        for (int i = 0; i < _units.Count; i++)
        {
            _units[i].SetManualActive(enabled);
        }
        Debug.Log("[SydneyTLANArena] Warmup goal siren override " + (enabled ? "enabled on both ends." : "disabled on both ends."));
    }

    private void SetManualPeriodLightState(bool enabled)
    {
        _manualPeriodLightState = enabled;
        UpdatePhaseState();
        Debug.Log("[SydneyTLANArena] Warmup green end-of-period light override " + (enabled ? "enabled on both ends." : "disabled on both ends."));
    }

    private void OnGoalScored(GoalScored payload)
    {
        UpdatePhaseState();
        if (_manualOverride)
        {
            return;
        }

        int scoredEnd = DetermineScoredEnd(payload);
        if (scoredEnd == 0)
        {
            _lastScoredEnd = 0;
            ActivateScoredEnd(0);
            Debug.LogWarning("[SydneyTLANArena] Goal scored event did not expose a usable end position or scoring team; siren not triggered.");
            return;
        }

        _lastScoredEnd = scoredEnd;
        if (_lastPhase == GamePhase.Replay)
        {
            // A delayed goal notification may arrive after replay starts. Keep
            // waiting for its puck to enter the net instead of lighting early.
            if (_replayScoredEnd != scoredEnd)
            {
                _replayScoredEnd = scoredEnd;
                _replayGoalProgress = float.MinValue;
                _replayGoalApproachSeen = false;
                _replayGoalBoundsResolved = false;
                _replayGoalMouthBounds = default;
                _replayGoalTriggered = false;
                ActivateScoredEnd(0);
            }
            return;
        }

        if (ActivateScoredEnd(scoredEnd))
        {
            Debug.Log("[SydneyTLANArena] Triggered Sydney emergency siren only at the scored goal end (z side " + scoredEnd + ").");
        }
    }

    private bool ActivateScoredEnd(int scoredEnd)
    {
        if (_manualOverride) return false;

        SydneyGoalSirenUnit target = null;
        for (int i = 0; i < _units.Count; i++)
        {
            _units[i].ClearGoalActive();
            if (target == null && scoredEnd != 0 && _units[i].Side == scoredEnd)
            {
                target = _units[i];
            }
        }
        if (target == null) return false;
        target.Trigger();
        return true;
    }

    private static int DetermineScoredEnd(GoalScored goal)
    {
        // Goal.Team is the defending team. Use the actual opposite goal's
        // world position, including when the notified puck has already reset.
        PlayerTeam defendingTeam = goal.ByTeam == PlayerTeam.Red ? PlayerTeam.Blue :
            goal.ByTeam == PlayerTeam.Blue ? PlayerTeam.Red : PlayerTeam.None;
        if (defendingTeam != PlayerTeam.None)
        {
            Goal targetGoal = GoalRegistry.GetGoal(defendingTeam);
            if (targetGoal != null)
            {
                int side = GetGoalEnd(targetGoal.MouthBounds.center.z);
                if (side != 0) return side;
            }
        }
        if (goal.Puck && Mathf.Abs(goal.Puck.transform.position.z) > 5f)
            return GetGoalEnd(goal.Puck.transform.position.z);
        return 0;
    }

    private static int GetGoalEnd(float worldZ)
    {
        return worldZ > 0f ? 1 : worldZ < 0f ? -1 : 0;
    }

    private static Renderer FindRenderer(GameObject root, string objectName)
    {
        Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] != null && string.Equals(renderers[i].gameObject.name, objectName, StringComparison.OrdinalIgnoreCase))
            {
                return renderers[i];
            }
        }

        return null;
    }

    private static Bounds GetSirenLightingBounds(GameObject arenaRoot)
    {
        Bounds bounds = new Bounds(arenaRoot.transform.position, Vector3.zero);
        foreach (MeshRenderer renderer in arenaRoot.GetComponentsInChildren<MeshRenderer>(true))
        {
            if (TlanSydneyAdapter.IsSydneySkyRenderer(renderer) ||
                renderer.name.StartsWith("Env_", StringComparison.OrdinalIgnoreCase) ||
                renderer.name.StartsWith("Bridge_", StringComparison.OrdinalIgnoreCase) ||
                renderer.name.StartsWith("Sydney", StringComparison.Ordinal)) continue;
            // The harbour, skyline and bridge backdrop span over a kilometre.
            // Measure only the stadium/stands and exclude runtime effects.
            bounds.Encapsulate(renderer.bounds);
        }
        return bounds;
    }

    private static float GetSirenLightRange(Vector3 source, Bounds arenaBounds)
    {
        Vector3 delta = source - arenaBounds.center;
        Vector3 extent = arenaBounds.extents;
        Vector3 farthest = new Vector3(Mathf.Abs(delta.x) + extent.x,
            Mathf.Abs(delta.y) + extent.y, Mathf.Abs(delta.z) + extent.z);
        // Unity lights need a finite culling radius. Put it beyond even the
        // farthest stadium corner; distance attenuation determines visible reach.
        return Mathf.Max(1f, farthest.magnitude * 1.25f);
    }

    private void OnDisable()
    {
        _sirenCamera.Restore();
    }

    private void OnDestroy()
    {
        Release();
    }

    private void Release()
    {
        _sirenCamera.Restore();
        if (_subscribed)
        {
            EventManager.Unsubscribe<GoalScored>(OnGoalScored);
            _subscribed = false;
        }
        if (_gameStateSubscribed)
        {
            EventManager.Unsubscribe<GameStateChanged>(OnGameStateChanged);
            _gameStateSubscribed = false;
        }
        if (_chatSubscribed)
        {
            EventManager.Unsubscribe<ChatCommandReceived>(OnServerChatCommand);
            _chatSubscribed = false;
        }

        if (ReferenceEquals(_activeController, this))
        {
            _activeController = null;
        }

        for (int i = 0; i < _units.Count; i++)
        {
            _units[i].Dispose();
        }
        _units.Clear();
    }

    private sealed class SydneyGoalSirenUnit
    {
        private const int RuntimeLightLayer = 2;
        private const float SirenEmitterRadius = 0.145f;
        private const float SirenAssemblyScale = 0.84f;
        private const float PeriodAmbientRange = 12f;
        // One full revolution in about 0.966 seconds.
        private const float RotationSpeed = 372.6f;
        private const float DomeGlassAlpha = 0.16f;
        private const float SirenBarAlpha = 0.82f;
        private const float SirenBeamIntensity = 18f;
        private const float SirenBarEmission = 2f;
        private const float SirenGlowPulseDepth = 0.2f;
        private const float PeriodIntensityMultiplier = 3f;
        private const float PeriodPointIntensity = 1.8f;
        private const float PeriodDomeIntensity = 0.48f;
        private readonly Renderer _sourceDomeRenderer;
        private readonly Renderer _domeRenderer;
        private readonly int _side;
        private float _intensityMultiplier;
        private float _housingGlowMultiplier;
        private readonly Material _domeMaterial;
        private readonly Material _sirenHousingMaterial;
        private readonly Material _rotorMaterial;
        private readonly Material _periodEmitterMaterial;
        private readonly GameObject _rotorRoot;
        private readonly GameObject _glassDomeObject;
        private readonly Renderer[] _blades;
        private readonly Renderer _sirenLampRenderer;
        private readonly Light[] _beamLights;
        private readonly SydneySirenBeamVisual _beamVisual;
        private readonly Light _periodLight;
        private readonly Renderer _periodEmitterRenderer;
        private readonly Color _sirenColor = new Color(1f, 42f / 255f, 26f / 255f, 1f);
        private readonly Color _periodColor = new Color(0.02f, 1f, 0.04f, 1f);
        private float _angle;
        private bool _goalActive;
        private bool _manualActive;
        private bool _periodLightActive;
        private readonly bool _sourceDomeWasEnabled;
        private readonly int _sourceDomeLayer;
        private readonly Material[] _sourceDomeMaterials;
        private readonly UnityEngine.Rendering.ShadowCastingMode _sourceShadowCastingMode;
        private readonly bool _sourceReceiveShadows;

        public int Side => _side;
        public bool NeedsTick => _manualActive || _goalActive;

        public SydneyGoalSirenUnit(Renderer domeRenderer, int side, float intensityMultiplier, float housingGlowMultiplier, float lightRange)
        {
            _sourceDomeRenderer = domeRenderer;
            _sourceDomeWasEnabled = domeRenderer.enabled;
            _sourceDomeLayer = domeRenderer.gameObject.layer;
            _sourceDomeMaterials = domeRenderer.sharedMaterials;
            _sourceShadowCastingMode = domeRenderer.shadowCastingMode;
            _sourceReceiveShadows = domeRenderer.receiveShadows;
            _side = side;
            _intensityMultiplier = Mathf.Clamp(intensityMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
            _housingGlowMultiplier = Mathf.Clamp(housingGlowMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
            Material domeGlassMaterial = CreateGlassMaterial("Sydney Goal Dome Glass (Runtime)");
            // Draw the translucent cover after the inner bars. Red scoring
            // uses a faint emissive overlay; the green period material remains
            // independent and opacity stays fixed throughout rotation.
            if (domeGlassMaterial != null) domeGlassMaterial.renderQueue = 3010;
            MeshFilter sourceMeshFilter = domeRenderer.GetComponent<MeshFilter>();
            if (domeGlassMaterial != null && sourceMeshFilter != null && sourceMeshFilter.sharedMesh != null)
            {
                _glassDomeObject = new GameObject("SydneyGoalDomeGlassRuntime");
                _glassDomeObject.transform.SetParent(domeRenderer.transform.parent, false);
                _glassDomeObject.transform.localPosition = domeRenderer.transform.localPosition;
                _glassDomeObject.transform.localRotation = domeRenderer.transform.localRotation;
                _glassDomeObject.transform.localScale = domeRenderer.transform.localScale;
                MeshFilter glassMeshFilter = _glassDomeObject.AddComponent<MeshFilter>();
                glassMeshFilter.sharedMesh = sourceMeshFilter.sharedMesh;
                MeshRenderer glassRenderer = _glassDomeObject.AddComponent<MeshRenderer>();
                glassRenderer.sharedMaterial = domeGlassMaterial;
                glassRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                glassRenderer.receiveShadows = false;
                _glassDomeObject.layer = RuntimeLightLayer;
                _domeRenderer = glassRenderer;
                _domeMaterial = domeGlassMaterial;
                domeRenderer.enabled = false;
            }
            else
            {
                _glassDomeObject = null;
                _domeMaterial = domeGlassMaterial ?? domeRenderer.material;
                _domeRenderer = domeRenderer;
                domeRenderer.sharedMaterial = _domeMaterial;
                domeRenderer.gameObject.layer = RuntimeLightLayer;
                ConfigureDomeAsGlass();
            }

            _domeRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _domeRenderer.receiveShadows = false;
            _sirenHousingMaterial = CreateSirenEmitterMaterial("Sydney Red Beacon Housing (Runtime)");
            if (_sirenHousingMaterial != null) _sirenHousingMaterial.renderQueue = 3010;
            _rotorMaterial = CreateSirenEmitterMaterial();

            _rotorRoot = new GameObject("SydneyGoalSirenRotor");
            _rotorRoot.transform.SetParent(domeRenderer.transform, false);
            _rotorRoot.transform.localPosition = Vector3.zero;
            _rotorRoot.transform.localScale = Vector3.one * SirenAssemblyScale;
            _rotorRoot.layer = RuntimeLightLayer;

            // A compact glowing lamp anchors the beacon inside its clear cover.
            // It shares the bars' emissive material and gentle pulse, while the
            // two spotlights supply all of the surrounding red illumination.
            GameObject sirenLamp = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sirenLamp.name = "SydneyGoalSirenEmissiveLamp";
            sirenLamp.transform.SetParent(_rotorRoot.transform, false);
            sirenLamp.transform.localScale = Vector3.one * 0.12f;
            sirenLamp.layer = RuntimeLightLayer;
            Collider sirenLampCollider = sirenLamp.GetComponent<Collider>();
            if (sirenLampCollider != null)
            {
                sirenLampCollider.enabled = false;
                UnityEngine.Object.Destroy(sirenLampCollider);
            }
            _sirenLampRenderer = sirenLamp.GetComponent<MeshRenderer>();
            _sirenLampRenderer.sharedMaterial = _rotorMaterial;
            _sirenLampRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _sirenLampRenderer.receiveShadows = false;
            _sirenLampRenderer.enabled = false;

            _blades = new Renderer[2];
            _beamLights = new Light[2];
            for (int i = 0; i < 2; i++)
            {
                GameObject blade = CreateSirenBlade("SydneyGoalSirenBlade_" + i, i == 0 ? 0f : Mathf.PI);
                blade.transform.SetParent(_rotorRoot.transform, false);
                blade.layer = RuntimeLightLayer;
                MeshRenderer bladeRenderer = blade.GetComponent<MeshRenderer>();
                bladeRenderer.sharedMaterial = _rotorMaterial;
                bladeRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                bladeRenderer.receiveShadows = false;
                bladeRenderer.enabled = false;
                _blades[i] = bladeRenderer;

                GameObject beamObject = new GameObject("SydneyGoalSirenBeam_" + i);
                beamObject.transform.SetParent(_rotorRoot.transform, false);
                // The lamp is mounted at the leading edge of each rotating bar.
                // Its spot direction points radially away from the rotor centre,
                // so the illumination sweeps with the beacon instead of pulsing
                // from a fixed point at the middle of the dome.
                Vector3 radial = i == 0 ? Vector3.forward : Vector3.back;
                beamObject.transform.localPosition = radial * SirenEmitterRadius;
                beamObject.transform.localRotation = Quaternion.LookRotation(radial, Vector3.up);
                beamObject.layer = RuntimeLightLayer;
                Light beam = beamObject.AddComponent<Light>();
                beam.type = LightType.Spot;
                beam.range = lightRange;
                // A lens-like core with a broad soft edge sweeps walls, props
                // and the ground, including below the horizontal beam axis.
                beam.spotAngle = 40f;
                beam.innerSpotAngle = 24f;
                beam.color = _sirenColor;
                beam.intensity = 0f;
                beam.shadows = LightShadows.None;
                beam.renderMode = LightRenderMode.ForcePixel;
                // Illuminate the boards/ice on every scenery light channel,
                // excluding the beacon's own glass and emitter meshes.
                beam.renderingLayerMask = -1;
                beam.cullingMask = ~(1 << RuntimeLightLayer);
                beam.enabled = false;
                _beamLights[i] = beam;
            }
            _beamVisual = new SydneySirenBeamVisual(_beamLights, RuntimeLightLayer);

            GameObject periodLightObject = new GameObject("SydneyGoalEndOfPeriodGreenLight");
            periodLightObject.transform.SetParent(domeRenderer.transform, false);
            periodLightObject.transform.localPosition = Vector3.zero;
            periodLightObject.layer = RuntimeLightLayer;
            _periodLight = periodLightObject.AddComponent<Light>();
            _periodLight.type = LightType.Point;
            _periodLight.range = PeriodAmbientRange;
            _periodLight.color = _periodColor;
            _periodLight.intensity = 0f;
            _periodLight.shadows = LightShadows.None;
            _periodLight.renderMode = LightRenderMode.ForcePixel;
            _periodLight.cullingMask = ~0;
            _periodLight.enabled = false;

            GameObject periodEmitterObject = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            periodEmitterObject.name = "SydneyGoalEndOfPeriodGreenEmitter";
            periodEmitterObject.transform.SetParent(domeRenderer.transform, false);
            periodEmitterObject.transform.localPosition = Vector3.zero;
            periodEmitterObject.transform.localScale = Vector3.one * 0.18f;
            periodEmitterObject.layer = RuntimeLightLayer;
            Component periodCollider = periodEmitterObject.GetComponent("SphereCollider");
            if (periodCollider != null)
            {
                UnityEngine.Object.Destroy(periodCollider);
            }
            _periodEmitterMaterial = CreateGlassMaterial("Sydney Goal Green Glass LED (Runtime)");
            if (_periodEmitterMaterial != null)
            {
                _periodEmitterMaterial.EnableKeyword("_EMISSION");
                periodEmitterObject.GetComponent<MeshRenderer>().sharedMaterial = _periodEmitterMaterial;
            }
            _periodEmitterRenderer = periodEmitterObject.GetComponent<MeshRenderer>();
            _periodEmitterRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _periodEmitterRenderer.receiveShadows = false;
            _periodEmitterRenderer.enabled = false;

            Debug.Log("[SydneyTLANArena] Red siren bars use shader '" +
                      (_rotorMaterial == null ? "none" : _rotorMaterial.shader.name) +
                      "'; material emission=" + (_rotorMaterial != null && _rotorMaterial.HasProperty("_EmissionColor")) +
                      ", two feathered additive cone meshes, red-orange 40/24-degree spotlights, fixed " + RotationSpeed.ToString("0.#") + " degrees/s, arena lighting envelope=" + lightRange.ToString("0.#") + "m.");
            SetActive(false);
        }

        private static GameObject CreateSirenBlade(string name, float centreAngle)
        {
            Vector3 radial = new Vector3(Mathf.Sin(centreAngle), 0f, Mathf.Cos(centreAngle));
            GameObject bladeObject = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            bladeObject.name = name;
            bladeObject.transform.localPosition = radial * 0.10f;
            bladeObject.transform.localRotation = Quaternion.Euler(0f, centreAngle * Mathf.Rad2Deg, 0f);
            // Two rounded vertical glass bars orbit on opposite sides of the
            // rotor. Cylinder height is two units, giving each bar 0.24m height
            // before the assembly scale, inside the 0.38m-high cover.
            bladeObject.transform.localScale = new Vector3(0.06f, 0.12f, 0.06f);
            Collider collider = bladeObject.GetComponent<Collider>();
            if (collider != null)
            {
                collider.enabled = false;
                UnityEngine.Object.Destroy(collider);
            }
            return bladeObject;
        }

        public void Trigger()
        {
            if (_manualActive)
            {
                return;
            }

            _goalActive = true;
            _angle = 0f;
            SetActive(true);
        }

        public void SetBeamIntensityMultiplier(float intensityMultiplier)
        {
            _intensityMultiplier = Mathf.Clamp(intensityMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
            UpdateBeamState(_manualActive || _goalActive);
        }

        public void SetHousingGlowMultiplier(float glowMultiplier)
        {
            _housingGlowMultiplier = Mathf.Clamp(glowMultiplier, SydneyAdapterConfig.MinSirenIntensity, SydneyAdapterConfig.MaxSirenIntensity);
            UpdateSirenGlow(_manualActive || _goalActive, Camera.main);
        }

        public void ClearGoalActive()
        {
            _goalActive = false;
            if (!_manualActive)
            {
                SetActive(false);
            }
        }

        public void SetManualActive(bool active)
        {
            _manualActive = active;
            if (active)
            {
                _goalActive = false;
                _angle = 0f;
                SetActive(true);
            }
            else
            {
                _goalActive = false;
                SetActive(false);
            }
        }

        public void SetPeriodLightActive(bool active)
        {
            if (_periodLightActive == active)
            {
                return;
            }
            _periodLightActive = active;
            if (!_manualActive && !_goalActive)
            {
                SetActive(false);
            }
        }

        public void Tick(float deltaTime, Camera camera)
        {
            if (!_manualActive && !_goalActive)
            {
                return;
            }

            AdvanceRotation(deltaTime);
            UpdateSirenGlow(true, camera);
            _beamVisual.UpdateView(camera);
        }

        private void AdvanceRotation(float deltaTime)
        {
            _angle = (_angle + RotationSpeed * deltaTime) % 360f;
            _rotorRoot.transform.localRotation = Quaternion.Euler(0f, _angle, 0f);
        }

        public void MaintainMaterialBindings()
        {
            _beamVisual.MaintainMaterials();
            if (_sirenLampRenderer != null && _sirenLampRenderer.sharedMaterial != _rotorMaterial)
            {
                _sirenLampRenderer.sharedMaterial = _rotorMaterial;
            }
            Material housing = (_manualActive || _goalActive) && _sirenHousingMaterial != null ? _sirenHousingMaterial : _domeMaterial;
            if (_domeRenderer != null && _domeRenderer.sharedMaterial != housing)
            {
                _domeRenderer.sharedMaterial = housing;
            }
            if (_sourceDomeRenderer != null && _sourceDomeRenderer != _domeRenderer && _sourceDomeRenderer.enabled)
            {
                _sourceDomeRenderer.enabled = false;
            }
            for (int i = 0; i < _blades.Length; i++)
            {
                if (_rotorMaterial != null && _blades[i] != null && _blades[i].sharedMaterial != _rotorMaterial)
                {
                    _blades[i].sharedMaterial = _rotorMaterial;
                }
            }
            if (_periodEmitterMaterial != null && _periodEmitterRenderer != null &&
                _periodEmitterRenderer.sharedMaterial != _periodEmitterMaterial)
            {
                _periodEmitterRenderer.sharedMaterial = _periodEmitterMaterial;
            }
        }

        public void Dispose()
        {
            _beamVisual.Dispose();
            if (_rotorRoot != null)
            {
                UnityEngine.Object.Destroy(_rotorRoot);
            }
            if (_glassDomeObject != null)
            {
                UnityEngine.Object.Destroy(_glassDomeObject);
            }
            if (_periodLight != null)
            {
                UnityEngine.Object.Destroy(_periodLight.gameObject);
            }
            if (_periodEmitterRenderer != null)
            {
                UnityEngine.Object.Destroy(_periodEmitterRenderer.gameObject);
            }
            if (_rotorMaterial != null)
            {
                UnityEngine.Object.Destroy(_rotorMaterial);
            }
            if (_periodEmitterMaterial != null)
            {
                UnityEngine.Object.Destroy(_periodEmitterMaterial);
            }
            if (_sourceDomeRenderer != null)
            {
                _sourceDomeRenderer.sharedMaterials = _sourceDomeMaterials;
                _sourceDomeRenderer.gameObject.layer = _sourceDomeLayer;
                _sourceDomeRenderer.enabled = _sourceDomeWasEnabled;
                _sourceDomeRenderer.shadowCastingMode = _sourceShadowCastingMode;
                _sourceDomeRenderer.receiveShadows = _sourceReceiveShadows;
            }
            if (_domeMaterial != null) UnityEngine.Object.Destroy(_domeMaterial);
            if (_sirenHousingMaterial != null) UnityEngine.Object.Destroy(_sirenHousingMaterial);
        }

        private void SetActive(bool active)
        {
            Material housing = active && _sirenHousingMaterial != null ? _sirenHousingMaterial : _domeMaterial;
            if (_domeRenderer != null && _domeRenderer.sharedMaterial != housing)
            {
                _domeRenderer.sharedMaterial = housing;
            }
            if (_sourceDomeRenderer != null && _sourceDomeRenderer != _domeRenderer)
            {
                _sourceDomeRenderer.enabled = false;
            }

            for (int i = 0; i < _blades.Length; i++)
            {
                if (_rotorMaterial != null && _blades[i].sharedMaterial != _rotorMaterial)
                {
                    _blades[i].sharedMaterial = _rotorMaterial;
                }
                _blades[i].enabled = active;
            }
            _sirenLampRenderer.enabled = active;
            UpdateBeamState(active);

            bool periodActive = !active && _periodLightActive;
            _periodLight.enabled = periodActive;
            _periodLight.intensity = periodActive ? PeriodPointIntensity * PeriodIntensityMultiplier : 0f;
            _periodEmitterRenderer.enabled = periodActive;
            if (_periodEmitterMaterial != null && _periodEmitterRenderer.sharedMaterial != _periodEmitterMaterial)
            {
                _periodEmitterRenderer.sharedMaterial = _periodEmitterMaterial;
            }
            // Fixed-opacity, non-emitting glass: brightness belongs to the two
            // inner red bars. Lighting the whole shell hides their rotation.
            Color domeColor = active
                ? new Color(0.32f, 0.012f, 0.008f, DomeGlassAlpha)
                : (periodActive
                    ? new Color(0.015f, 0.40f, 0.025f, DomeGlassAlpha)
                    : new Color(0.22f, 0.25f, 0.28f, DomeGlassAlpha));
            SetColor(housing, "_BaseColor", domeColor);
            SetColor(housing, "_Color", domeColor);

            if (housing.HasProperty("_EmissionColor"))
            {
                housing.SetColor("_EmissionColor", Color.black);
            }
            housing.DisableKeyword("_EMISSION");
            UpdateSirenGlow(active);
            if (_periodEmitterMaterial != null)
            {
                Color emitterColor = periodActive
                    ? new Color(_periodColor.r * PeriodDomeIntensity * 4.5f * PeriodIntensityMultiplier, _periodColor.g * PeriodDomeIntensity * 4.5f * PeriodIntensityMultiplier, _periodColor.b * PeriodDomeIntensity * 4.5f * PeriodIntensityMultiplier, 1f)
                    : Color.black;
                SetColor(_periodEmitterMaterial, "_BaseColor", emitterColor);
                SetColor(_periodEmitterMaterial, "_Color", emitterColor);
                if (_periodEmitterMaterial.HasProperty("_EmissionColor"))
                {
                    _periodEmitterMaterial.SetColor("_EmissionColor", emitterColor);
                }
            }
        }

        private void UpdateBeamState(bool active)
        {
            for (int i = 0; i < _beamLights.Length; i++)
            {
                _beamLights[i].enabled = active;
                _beamLights[i].intensity = active ? SirenBeamIntensity * _intensityMultiplier : 0f;
            }
            _beamVisual.SetActive(active, _intensityMultiplier);
        }

        private void UpdateSirenGlow(bool active, Camera camera = null)
        {
            // A cosine swell twice per revolution peaks as either opposing
            // spotlight faces the camera. Keep real illumination steady and
            // the glass alpha constant; brightness alone follows the rotor.
            float phase = Mathf.Cos(_angle * Mathf.Deg2Rad * 2f);
            if (camera != null)
            {
                Vector3 view = camera.transform.position - _rotorRoot.transform.position;
                view.y = 0f;
                if (view.sqrMagnitude > 0.0001f)
                {
                    float facing = Vector3.Dot(_beamLights[0].transform.forward, view.normalized);
                    phase = 2f * facing * facing - 1f;
                }
            }
            float pulse = 1f - SirenGlowPulseDepth +
                          SirenGlowPulseDepth * phase;
            float intensity = active ? _intensityMultiplier : 0f;
            float glow = active ? _housingGlowMultiplier : 0f;
            _beamVisual.UpdateGlow(intensity, pulse);
            // Housing and bulb glow have their own linear scale. Beam changes
            // do not affect either material or the constant glass opacity.
            if (_sirenHousingMaterial != null)
            {
                float housingGlow = glow * Mathf.Lerp(0.08f, 0.8f, (phase + 1f) * 0.5f);
                if (_sirenHousingMaterial.HasProperty("_EmissionColor"))
                {
                    _sirenHousingMaterial.EnableKeyword("_EMISSION");
                    _sirenHousingMaterial.SetColor("_EmissionColor", _sirenColor * housingGlow);
                }
                else
                {
                    Color housingTint = _sirenColor * (0.32f + housingGlow * 0.25f);
                    housingTint.a = DomeGlassAlpha;
                    SetColor(_sirenHousingMaterial, "_BaseColor", housingTint);
                    SetColor(_sirenHousingMaterial, "_Color", housingTint);
                }
            }
            if (_rotorMaterial == null) return;

            float emission = SirenBarEmission * glow * pulse;
            bool hasEmission = _rotorMaterial.HasProperty("_EmissionColor");
            float tint = hasEmission ? 0.12f * glow : emission;
            Color rotorColor = new Color(_sirenColor.r * tint, _sirenColor.g * tint, _sirenColor.b * tint, SirenBarAlpha);
            SetColor(_rotorMaterial, "_BaseColor", rotorColor);
            SetColor(_rotorMaterial, "_Color", rotorColor);
            if (hasEmission)
            {
                _rotorMaterial.EnableKeyword("_EMISSION");
                _rotorMaterial.SetColor("_EmissionColor", _sirenColor * emission);
            }
        }

        private void ConfigureDomeAsGlass()
        {
            if (_domeMaterial == null)
            {
                return;
            }

            ConfigureGlassMaterial(_domeMaterial);
        }

        private static Material CreateSirenEmitterMaterial(string name = "Sydney Goal Siren Emissive Red Glass Bars (Runtime)")
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null || !shader.isSupported) return CreateGlassMaterial(name);

            Material material = new Material(shader) { name = name };
            ConfigureGlassMaterial(material);
            material.EnableKeyword("_EMISSION");
            if (material.HasProperty("_EmissionMap")) material.SetTexture("_EmissionMap", Texture2D.whiteTexture);
            // The bar emission controls their glow. Strong arena lights must
            // not create white specular hotspots that obscure the red bars.
            if (material.HasProperty("_Metallic")) material.SetFloat("_Metallic", 0f);
            if (material.HasProperty("_SpecularHighlights")) material.SetFloat("_SpecularHighlights", 0f);
            if (material.HasProperty("_EnvironmentReflections")) material.SetFloat("_EnvironmentReflections", 0f);
            material.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
            material.EnableKeyword("_ENVIRONMENTREFLECTIONS_OFF");
            return material;
        }

        private static Material CreateGlassMaterial(string name)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Transparent");
            if (shader == null)
            {
                return null;
            }

            Material material = new Material(shader)
            {
                name = name,
                renderQueue = 3000
            };
            ConfigureGlassMaterial(material);
            return material;
        }

        private static void ConfigureGlassMaterial(Material material)
        {
            if (material == null)
            {
                return;
            }

            if (material.HasProperty("_Surface"))
            {
                material.SetFloat("_Surface", 1f);
            }
            if (material.HasProperty("_Blend"))
            {
                material.SetFloat("_Blend", 0f);
            }
            if (material.HasProperty("_AlphaClip"))
            {
                material.SetFloat("_AlphaClip", 0f);
            }
            if (material.HasProperty("_SrcBlend"))
            {
                material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            }
            if (material.HasProperty("_DstBlend"))
            {
                material.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            }
            if (material.HasProperty("_SrcBlendAlpha"))
            {
                material.SetFloat("_SrcBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
            }
            if (material.HasProperty("_DstBlendAlpha"))
            {
                material.SetFloat("_DstBlendAlpha", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            }
            if (material.HasProperty("_ZWrite"))
            {
                material.SetFloat("_ZWrite", 0f);
            }
            if (material.HasProperty("_Cull"))
            {
                material.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Back);
            }
            material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            material.DisableKeyword("_ALPHAMODULATE_ON");
            material.DisableKeyword("_ALPHATEST_ON");
            material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
            material.renderQueue = 3000;
            material.SetOverrideTag("RenderType", "Transparent");
        }

        private static void SetColor(Material material, string property, Color color)
        {
            if (material != null && material.HasProperty(property))
            {
                material.SetColor(property, color);
            }
        }
    }
}
