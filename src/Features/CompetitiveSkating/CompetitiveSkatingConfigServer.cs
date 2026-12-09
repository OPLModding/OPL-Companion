using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace OPLServerBanners;

internal sealed class CompetitiveSkatingStoredConfig
{
    public bool ApplySkatingConfigOnStartup { get; set; } = true;

    public CompetitiveSkatingSettingsData Settings { get; set; } = new CompetitiveSkatingSettingsData();
}

internal static class CompetitiveSkatingConfigServer
{
    private const string ConfigFileName = "PakSkatingConfig.json";
    private const string LegacyConfigFileName = "skatingconfig.json";
    private const string MigrationBackupFileName = "PakSkatingConfig.pre-v1041.json";
    private const float SettingsRetryIntervalSeconds = 5f;

    private static readonly JsonSerializerSettings FileJsonSettings = new JsonSerializerSettings
    {
        Formatting = Formatting.Indented
    };

    private static bool isInitialized;
    private static bool messageHandlerRegistered;
    private static bool initialStateBroadcastSent;
    private static CustomMessagingManager? registeredMessagingManager;

    private static CompetitiveSkatingSettingsData? defaultSettings;
    private static CompetitiveSkatingSettingsData? savedSettings;
    private static CompetitiveSkatingSettingsData? currentSettings;
    private static bool applySkatingConfigOnStartup = true;
    private static string statusKind = "info";
    private static string statusMessage = "Waiting for CompetitiveSkating.dll to become available.";
    private static float nextSettingsRetryAt;
    private static bool bindRetryDisabled;

    private sealed class ViewRevision
    {
        internal string Session = SkatingPlugins.Session;
        internal string Token = Guid.NewGuid().ToString("N");
        internal CompetitiveSkatingSettingsData Live = null!;
        internal CompetitiveSkatingSettingsData? Saved;
    }
    private static readonly Dictionary<ulong, ViewRevision> views = new();
    private static readonly HashSet<ulong> panelClients = new();
    private static NetworkManager? connectionOwner;
    private static bool providerChanged;

    internal static void ProviderChanged()
    {
        providerChanged = true;
        views.Clear();
        currentSettings = defaultSettings = savedSettings = null;
        initialStateBroadcastSent = bindRetryDisabled = false;
        nextSettingsRetryAt = 0;
        // A remote client gets its panel layout from the server, independently of its local keybind mod.
        if (NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer || !NetworkManager.Singleton.IsConnectedClient)
            CompetitiveSkatingConfigRuntime.Reset();
    }

    public static void Initialize()
    {
        CompetitiveSkatingConfigRuntime.Reset();
        SkatingPlugins.Start();
        isInitialized = true;
        messageHandlerRegistered = false;
        initialStateBroadcastSent = false;
        registeredMessagingManager = null;
        defaultSettings = null;
        savedSettings = null;
        currentSettings = null;
        applySkatingConfigOnStartup = true;
        statusKind = "info";
        statusMessage = "Waiting for CompetitiveSkating.dll to become available.";
        nextSettingsRetryAt = 0f;
        bindRetryDisabled = false;
    }

    public static void Shutdown()
    {
        isInitialized = false;
        SkatingPlugins.Stop();
        views.Clear();
        UnregisterMessageHandler();
        initialStateBroadcastSent = false;
        defaultSettings = null;
        savedSettings = null;
        currentSettings = null;
        applySkatingConfigOnStartup = true;
        statusKind = "info";
        statusMessage = string.Empty;
        nextSettingsRetryAt = 0f;
        bindRetryDisabled = false;
        CompetitiveSkatingConfigRuntime.Reset();
    }

    public static void Tick()
    {
        if (!isInitialized)
        {
            return;
        }

        SkatingPlugins.Refresh();
        if (!EnsureMessageHandlerRegistered())
        {
            return;
        }

        if (providerChanged)
        {
            providerChanged = false;
            foreach (var clientId in new List<ulong>(panelClients))
                DeliverState(NetworkManager.Singleton, clientId, new CompetitiveSkatingConfigProtocol.State
                {
                    ProtocolVersion = CompetitiveSkatingConfigProtocol.CurrentVersion, RefreshRequired = true
                });
        }
        if (SkatingPlugins.OplAdapter != null || HasReadySettings() || bindRetryDisabled)
        {
            return;
        }

        if (Time.unscaledTime < nextSettingsRetryAt || !CompetitiveSkatingConfigRuntime.IsPluginLoaded())
        {
            return;
        }

        if (!EnsureSettingsReady() && !bindRetryDisabled)
            nextSettingsRetryAt = Time.unscaledTime + SettingsRetryIntervalSeconds;
    }

    private static bool EnsureMessageHandlerRegistered()
    {
        NetworkManager? networkManager = NetworkManager.Singleton;
        if (!isInitialized || networkManager == null || !networkManager.IsServer)
        {
            UnregisterMessageHandler();
            return false;
        }

        CustomMessagingManager? currentManager = networkManager.CustomMessagingManager;
        if (currentManager == null)
        {
            return false;
        }

        if (messageHandlerRegistered && ReferenceEquals(registeredMessagingManager, currentManager))
        {
            return true;
        }

        UnregisterMessageHandler();

        try
        {
            currentManager.RegisterNamedMessageHandler(CompetitiveSkatingConfigProtocol.ClientToServerListener, ReceiveRequest);
            ProviderChanged();
            connectionOwner = networkManager;
            connectionOwner.OnClientDisconnectCallback += ForgetView;
            registeredMessagingManager = currentManager;
            messageHandlerRegistered = true;
            return true;
        }
        catch (Exception exception)
        {
            Plugin.LogError($"Failed to register skating config handler: {exception}");
            registeredMessagingManager = null;
            messageHandlerRegistered = false;
            return false;
        }
    }

    private static void ForgetView(ulong clientId)
    {
        views.Remove(clientId);
        panelClients.Remove(clientId);
    }

    private static void UnregisterMessageHandler()
    {
        if (connectionOwner != null)
            connectionOwner.OnClientDisconnectCallback -= ForgetView;
        connectionOwner = null;
        views.Clear();
        panelClients.Clear();
        if (!messageHandlerRegistered || registeredMessagingManager == null)
        {
            registeredMessagingManager = null;
            messageHandlerRegistered = false;
            return;
        }

        try
        {
            registeredMessagingManager.UnregisterNamedMessageHandler(CompetitiveSkatingConfigProtocol.ClientToServerListener);
        }
        catch (Exception exception)
        {
            Plugin.LogError($"Failed to unregister skating config handler: {exception}");
        }
        finally
        {
            registeredMessagingManager = null;
            messageHandlerRegistered = false;
        }
    }

    private static bool EnsureSettingsReady()
    {
        if (SkatingPlugins.OplAdapter != null || bindRetryDisabled)
            return false;

        if (!CompetitiveSkatingConfigRuntime.TryEnsureBound(out string bindMessage, out bool isTerminalFailure))
        {
            statusKind = "warning";
            statusMessage = bindMessage;
            if (isTerminalFailure && !bindRetryDisabled)
            {
                bindRetryDisabled = true;
                Plugin.Log($"{bindMessage} Automatic retry probing is disabled until the next plugin reload.");
                BroadcastState();
            }

            return false;
        }

        bindRetryDisabled = false;

        if (HasReadySettings())
        {
            if (!initialStateBroadcastSent)
            {
                BroadcastState();
                initialStateBroadcastSent = true;
            }

            return true;
        }

        try
        {
            CompetitiveSkatingSettingsData runtimeSettings = CompetitiveSkatingConfigRuntime.CaptureCurrentSettings();
            if (CompetitiveSkatingConfigRuntime.AreAllZero(runtimeSettings))
            {
                Plugin.Log("CompetitiveSkating reported all-zero runtime values; using the OPL skating default preset.");
            }

            defaultSettings = CompetitiveSkatingConfigRuntime.CreateBuiltInDefaults();

            CompetitiveSkatingStoredConfig storedConfig = LoadOrCreateStoredConfig(defaultSettings, out string loadMessage);
            applySkatingConfigOnStartup = storedConfig.ApplySkatingConfigOnStartup;
            savedSettings = CompetitiveSkatingConfigRuntime.ClampAll(
                storedConfig.Settings ?? CompetitiveSkatingConfigRuntime.Clone(defaultSettings));
            currentSettings = applySkatingConfigOnStartup
                ? CompetitiveSkatingConfigRuntime.Clone(savedSettings)
                : CompetitiveSkatingConfigRuntime.Clone(defaultSettings);
            CompetitiveSkatingConfigRuntime.ApplySettings(currentSettings);
            statusKind = "success";
            statusMessage = BuildStartupStatusMessage(loadMessage, applySkatingConfigOnStartup);

            BroadcastState();
            initialStateBroadcastSent = true;
            return true;
        }
        catch (Exception exception)
        {
            statusKind = "error";
            statusMessage = "Skating config could not be initialized.";
            Plugin.LogError($"Failed to initialize skating config: {exception}");
            return false;
        }
    }

    private static CompetitiveSkatingStoredConfig LoadOrCreateStoredConfig(
        CompetitiveSkatingSettingsData defaults,
        out string loadMessage)
    {
        string configPath = GetConfigPath();
        Directory.CreateDirectory(Path.GetDirectoryName(configPath) ?? AppDomain.CurrentDomain.BaseDirectory);

        if (!File.Exists(configPath))
        {
            if (TryMigrateLegacyStoredConfig(defaults, out CompetitiveSkatingStoredConfig migratedConfig, out loadMessage))
            {
                SaveStoredConfig(migratedConfig);
                return migratedConfig;
            }

            CompetitiveSkatingStoredConfig createdConfig = CreateStoredConfig(
                defaults,
                ServerConfigManager.LegacyApplySkatingConfigOnStartup ?? true);
            SaveStoredConfig(createdConfig);
            loadMessage = "Created PakSkatingConfig.json from the current CompetitiveSkating defaults.";
            return createdConfig;
        }

        try
        {
            string json = File.ReadAllText(configPath);
            CompetitiveSkatingStoredConfig loadedConfig = DeserializeStoredConfig(json, defaults, out bool shouldResave, out bool usedLegacyShape);
            if (CompetitiveSkatingConfigRuntime.AreAllZero(loadedConfig.Settings))
            {
                loadedConfig.Settings = CompetitiveSkatingConfigRuntime.Clone(defaults);
                shouldResave = true;
                loadMessage = "Detected a zeroed PakSkatingConfig.json, so CompetitiveSkating defaults were restored.";
            }
            else if (usedLegacyShape)
            {
                loadMessage = "Loaded a legacy PakSkatingConfig.json format and upgraded it.";
            }
            else
            {
                loadMessage = "Loaded PakSkatingConfig.json.";
            }

            if (shouldResave)
            {
                CreateMigrationBackup(configPath);
                SaveStoredConfig(loadedConfig);
            }

            return loadedConfig;
        }
        catch (Exception exception)
        {
            Plugin.LogError($"Failed to load skating config file '{configPath}': {exception}");
            CompetitiveSkatingStoredConfig fallbackConfig = CreateStoredConfig(
                defaults,
                ServerConfigManager.LegacyApplySkatingConfigOnStartup ?? true);
            SaveStoredConfig(fallbackConfig);
            loadMessage = "PakSkatingConfig.json could not be read, so CompetitiveSkating defaults were restored.";
            return fallbackConfig;
        }
    }

    private static CompetitiveSkatingStoredConfig DeserializeStoredConfig(
        string json,
        CompetitiveSkatingSettingsData defaults,
        out bool shouldResave,
        out bool usedLegacyShape)
    {
        shouldResave = false;
        usedLegacyShape = false;

        if (string.IsNullOrWhiteSpace(json))
        {
            shouldResave = true;
            return CreateStoredConfig(defaults, ServerConfigManager.LegacyApplySkatingConfigOnStartup ?? true);
        }

        JObject root = JObject.Parse(json);
        if (HasStoredConfigShape(root))
        {
            JToken? settingsToken = root.GetValue("settings", StringComparison.OrdinalIgnoreCase);
            JObject? settingsObject = settingsToken as JObject;
            CompetitiveSkatingSettingsData settings = CompetitiveSkatingConfigRuntime.Clone(defaults);
            if (settingsObject != null && !ContainsOnlyZeroActiveSettings(settingsObject))
            {
                JsonConvert.PopulateObject(settingsObject.ToString(Formatting.None), settings);
            }
            else
            {
                shouldResave = true;
            }

            JToken? startupToken = root.GetValue("applySkatingConfigOnStartup", StringComparison.OrdinalIgnoreCase);
            bool startupToggle = startupToken?.Type == JTokenType.Boolean
                ? startupToken.Value<bool>()
                : ServerConfigManager.LegacyApplySkatingConfigOnStartup ?? true;

            int storedVersion = root.GetValue("configVersion", StringComparison.OrdinalIgnoreCase)?.Value<int?>() ?? 0;
            if (storedVersion < CompetitiveSkatingConfigRuntime.CurrentConfigVersion
                || !HasEveryActiveSetting(settingsObject)
                || HasObsoleteSettings(settingsObject))
            {
                shouldResave = true;
            }

            return CreateStoredConfig(CompetitiveSkatingConfigRuntime.ClampAll(settings), startupToggle);
        }

        usedLegacyShape = true;
        shouldResave = true;

        CompetitiveSkatingSettingsData legacySettings = CompetitiveSkatingConfigRuntime.Clone(defaults);
        JsonConvert.PopulateObject(json, legacySettings);
        return CreateStoredConfig(
            CompetitiveSkatingConfigRuntime.ClampAll(legacySettings),
            ServerConfigManager.LegacyApplySkatingConfigOnStartup ?? true);
    }

    private static bool TryMigrateLegacyStoredConfig(
        CompetitiveSkatingSettingsData defaults,
        out CompetitiveSkatingStoredConfig migratedConfig,
        out string loadMessage)
    {
        string legacyPath = GetLegacyConfigPath();
        migratedConfig = CreateStoredConfig(defaults, ServerConfigManager.LegacyApplySkatingConfigOnStartup ?? true);
        loadMessage = string.Empty;

        if (!File.Exists(legacyPath))
        {
            return false;
        }

        try
        {
            string json = File.ReadAllText(legacyPath);
            CompetitiveSkatingSettingsData legacySettings = CompetitiveSkatingConfigRuntime.Clone(defaults);
            if (!string.IsNullOrWhiteSpace(json))
            {
                JsonConvert.PopulateObject(json, legacySettings);
            }

            if (CompetitiveSkatingConfigRuntime.AreAllZero(legacySettings))
            {
                legacySettings = CompetitiveSkatingConfigRuntime.Clone(defaults);
                loadMessage = "Migrated a legacy zeroed skatingconfig.json to config\\PakSkatingConfig.json and restored CompetitiveSkating defaults.";
            }
            else
            {
                loadMessage = "Migrated legacy skatingconfig.json to config\\PakSkatingConfig.json.";
            }

            migratedConfig = CreateStoredConfig(
                CompetitiveSkatingConfigRuntime.ClampAll(legacySettings),
                ServerConfigManager.LegacyApplySkatingConfigOnStartup ?? true);
            return true;
        }
        catch (Exception exception)
        {
            Plugin.LogError($"Failed to migrate legacy skating config file '{legacyPath}': {exception}");
            return false;
        }
    }

    private static CompetitiveSkatingStoredConfig CreateStoredConfig(
        CompetitiveSkatingSettingsData settings,
        bool startupToggle)
    {
        return new CompetitiveSkatingStoredConfig
        {
            ApplySkatingConfigOnStartup = startupToggle,
            Settings = CompetitiveSkatingConfigRuntime.Clone(settings)
        };
    }

    private static bool HasStoredConfigShape(JObject root)
    {
        foreach (JProperty property in root.Properties())
        {
            if (string.Equals(property.Name, "settings", StringComparison.OrdinalIgnoreCase)
                || string.Equals(property.Name, "applySkatingConfigOnStartup", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasEveryActiveSetting(JObject? settings)
    {
        if (settings == null)
        {
            return false;
        }

        foreach (CompetitiveSkatingSettingDefinition definition in CompetitiveSkatingConfigRuntime.Definitions)
        {
            if (settings.GetValue(definition.FieldName, StringComparison.OrdinalIgnoreCase) == null)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasObsoleteSettings(JObject? settings)
    {
        return CompetitiveSkatingConfigRuntime.CurrentConfigVersion >= 2
               && settings?.GetValue(nameof(CompetitiveSkatingSettingsData.EdgeBrakeFriction), StringComparison.OrdinalIgnoreCase) != null;
    }

    private static bool ContainsOnlyZeroActiveSettings(JObject settings)
    {
        bool hasActiveValue = false;
        foreach (CompetitiveSkatingSettingDefinition definition in CompetitiveSkatingConfigRuntime.Definitions)
        {
            JToken? value = settings.GetValue(definition.FieldName, StringComparison.OrdinalIgnoreCase);
            if (value == null)
            {
                continue;
            }

            if (!float.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedValue)
                || Mathf.Abs(parsedValue) > 0.0001f)
            {
                return false;
            }

            hasActiveValue = true;
        }

        return hasActiveValue;
    }

    private static void CreateMigrationBackup(string configPath)
    {
        if (!File.Exists(configPath))
        {
            return;
        }

        string backupPath = Path.Combine(
            Path.GetDirectoryName(configPath) ?? AppDomain.CurrentDomain.BaseDirectory,
            MigrationBackupFileName);
        if (!File.Exists(backupPath))
        {
            File.Copy(configPath, backupPath);
            Plugin.Log($"Backed up the pre-v1041 skating config to '{backupPath}'.");
        }
    }

    private static void SaveStoredConfig(CompetitiveSkatingStoredConfig storedConfig)
    {
        string configPath = GetConfigPath();
        Directory.CreateDirectory(Path.GetDirectoryName(configPath) ?? AppDomain.CurrentDomain.BaseDirectory);
        storedConfig.Settings = CompetitiveSkatingConfigRuntime.ClampAll(
            storedConfig.Settings ?? new CompetitiveSkatingSettingsData());
        JObject settings = new JObject();
        foreach (CompetitiveSkatingSettingDefinition definition in CompetitiveSkatingConfigRuntime.Definitions)
        {
            settings[definition.FieldName] = CompetitiveSkatingConfigRuntime.GetValue(storedConfig.Settings, definition.Id);
        }

        JObject document = new JObject
        {
            ["ConfigVersion"] = CompetitiveSkatingConfigRuntime.CurrentConfigVersion,
            ["ApplySkatingConfigOnStartup"] = storedConfig.ApplySkatingConfigOnStartup,
            ["Settings"] = settings
        };
        string json = document.ToString(FileJsonSettings.Formatting);
        File.WriteAllText(configPath, json);
    }

    private static void SaveSettings(CompetitiveSkatingSettingsData settings)
    {
        SaveStoredConfig(CreateStoredConfig(settings, applySkatingConfigOnStartup));
    }

    private static void ReceiveRequest(ulong senderClientId, FastBufferReader reader)
    {
        try
        {
            string json = ReadJsonPayload(reader);
            CompetitiveSkatingConfigProtocol.Request? request = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonConvert.DeserializeObject<CompetitiveSkatingConfigProtocol.Request>(json);

            if (request == null)
            {
                SendState(senderClientId, "error", "Skating config request could not be read.");
                return;
            }

            SkatingPlugins.Refresh();
            if (SkatingPlugins.OplAdapter != null || request.ProtocolVersion != 0)
            {
                HandlePanelRequest(senderClientId, request, json);
                return;
            }

            switch (request.Action ?? string.Empty)
            {
                case CompetitiveSkatingConfigProtocol.ActionRequestState:
                    SendState(senderClientId);
                    break;
                case CompetitiveSkatingConfigProtocol.ActionApplySettings:
                    HandleApplySettings(senderClientId, request);
                    break;
                case CompetitiveSkatingConfigProtocol.ActionSaveSettings:
                    HandleSaveSettings(senderClientId, request);
                    break;
                case CompetitiveSkatingConfigProtocol.ActionSetValue:
                case CompetitiveSkatingConfigProtocol.ActionResetDefaults:
                case CompetitiveSkatingConfigProtocol.ActionReloadConfig:
                    if (EnsureAuthorized(senderClientId))
                    {
                        if (EnsureSettingsReady()) RunPakImmediate(request);
                        else SendState(senderClientId, statusKind, statusMessage);
                    }
                    break;
                default:
                    SendState(senderClientId, "warning", "That skating config action is not supported by this server.");
                    break;
            }
        }
        catch (Exception exception)
        {
            Plugin.LogError($"Failed to process skating config request: {exception}");
            SendState(senderClientId, "error", "The server failed to process that skating config request.");
        }
    }

    private static void HandlePanelRequest(ulong clientId, CompetitiveSkatingConfigProtocol.Request request, string json)
    {
        if (request.ProtocolVersion != CompetitiveSkatingConfigProtocol.CurrentVersion)
        {
            SendState(clientId, "warning", "Update OPL Companion to edit OPL Skating.");
            return;
        }
        panelClients.Add(clientId);
        var opl = SkatingPlugins.OplAdapter;
        string? message = null;
        string? kind = null;
        try
        {
            if (opl == null && SkatingPlugins.PakType != null) EnsureSettingsReady();
            if (request.Action != CompetitiveSkatingConfigProtocol.ActionRequestState)
            {
                message = EditPanel(clientId, request, json, opl);
                kind = "success";
            }
        }
        catch (Exception error)
        {
            kind = "error";
            message = error.GetBaseException().Message;
        }

        var state = BuildState(clientId, kind, message);
        state.ProtocolVersion = CompetitiveSkatingConfigProtocol.CurrentVersion;
        state.RequestId = request.RequestId;
        views.Remove(clientId);
        if (state.CanEditSettings)
        {
            var view = new ViewRevision { Live = state.Settings, Saved = state.SavedAvailable ? state.SavedSettings : null };
            views[clientId] = view;
            state.Revision = view.Token;
        }
        DeliverState(NetworkManager.Singleton, clientId, state);
    }

    private static string EditPanel(ulong clientId, CompetitiveSkatingConfigProtocol.Request request, string json, OplSkatingAdapter? opl)
    {
        bool allowed = ServerConfigManager.CompetitiveSkatingAdminPanelEnabled && IsClientAdmin(clientId);
        string provider = opl != null ? SkatingPlugins.Opl : SkatingPlugins.Pak;
        var view = RequireCurrentView(clientId, request, provider, allowed);
        // Earlier Pak integrations can still call the immediate operations outside the F3 draft editor.
        if (opl == null && (request.Action == CompetitiveSkatingConfigProtocol.ActionResetDefaults ||
            request.Action == CompetitiveSkatingConfigProtocol.ActionSetValue || request.Action == CompetitiveSkatingConfigProtocol.ActionReloadConfig))
        {
            if (!HasReadySettings() || !CompetitiveSkatingConfigRuntime.AreEquivalent(view.Live, CompetitiveSkatingConfigRuntime.CaptureCurrentSettings()) ||
                view.Saved == null || !CompetitiveSkatingConfigRuntime.AreEquivalent(view.Saved, savedSettings!))
                throw new InvalidOperationException("Skating settings changed. Reopen F3 to refresh.");
            return RunPakImmediate(request);
        }
        if (request.Action == CompetitiveSkatingConfigProtocol.ActionReadSaved) return "Loaded saved settings into the draft.";

        bool save = request.Action == CompetitiveSkatingConfigProtocol.ActionSaveSettings;
        if (!save && request.Action != CompetitiveSkatingConfigProtocol.ActionApplySettings)
            throw new InvalidOperationException("Unsupported skating action.");

        var definitions = opl == null ? CompetitiveSkatingConfigRuntime.Definitions : CompetitiveSkatingConfigRuntime.OplDefinitions;
        var supplied = JObject.Parse(json)["Settings"] as JObject;
        foreach (var definition in definitions)
        {
            var token = supplied?[definition.Id];
            if (token == null || (token.Type != JTokenType.Float && token.Type != JTokenType.Integer) ||
                float.IsNaN(token.Value<float>()) || float.IsInfinity(token.Value<float>()))
                throw new InvalidDataException("The draft must include a finite value for " + definition.Label + ".");
        }

        if (save && opl != null)
        {
            if (view.Saved == null) throw new IOException("Saved settings could not be read. Reopen F3 after repairing the file.");
            opl.Save(request.Settings, view.Saved);
        }
        else
        {
            var current = save ? savedSettings : (opl?.ReadLive() ?? CompetitiveSkatingConfigRuntime.CaptureCurrentSettings());
            var expected = save ? view.Saved : view.Live;
            if (current == null || expected == null || !(opl?.Matches(current, expected) ?? CompetitiveSkatingConfigRuntime.AreEquivalent(current, expected)))
                throw new InvalidOperationException("Settings changed since this draft was opened. Reopen F3 to refresh.");
            if (opl != null) opl.Submit(request.Settings);
            else
            {
                var draft = CompetitiveSkatingConfigRuntime.ClampAll(request.Settings);
                if (save)
                {
                    SaveSettings(draft);
                    savedSettings = draft;
                }
                else
                {
                    CompetitiveSkatingConfigRuntime.ApplySettings(draft);
                    currentSettings = draft;
                }
            }
        }
        BroadcastState();
        return save ? "Saved the draft to disk." : "Applied the draft to live skating.";
    }

    private static ViewRevision RequireCurrentView(ulong clientId, CompetitiveSkatingConfigProtocol.Request request,
        string provider, bool allowed)
    {
        if (!allowed) throw new InvalidOperationException("Only listed server admins can edit skating settings while F3 is enabled.");
        if (request.ProtocolVersion != CompetitiveSkatingConfigProtocol.CurrentVersion || request.Provider != provider ||
            !views.TryGetValue(clientId, out var view) || request.Revision != view.Token || view.Session != SkatingPlugins.Session)
            throw new InvalidOperationException("This view is out of date. Reopen F3 to refresh.");
        return view;
    }

    private static void HandleApplySettings(ulong senderClientId, CompetitiveSkatingConfigProtocol.Request request)
    {
        if (!EnsureAuthorized(senderClientId))
        {
            return;
        }

        if (!EnsureSettingsReady())
        {
            SendState(senderClientId, statusKind, statusMessage);
            return;
        }

        try
        {
            currentSettings = CompetitiveSkatingConfigRuntime.ClampAll(request.Settings ?? new CompetitiveSkatingSettingsData());
            CompetitiveSkatingConfigRuntime.ApplySettings(currentSettings);
            BroadcastState("success", BuildSubmitStatusMessage());
        }
        catch (Exception exception)
        {
            Plugin.LogError($"Failed to apply submitted skating config: {exception}");
            SendState(senderClientId, "error", "The server could not apply the submitted skating config.");
        }
    }

    private static void HandleSaveSettings(ulong senderClientId, CompetitiveSkatingConfigProtocol.Request request)
    {
        if (!EnsureAuthorized(senderClientId))
        {
            return;
        }

        if (!EnsureSettingsReady())
        {
            SendState(senderClientId, statusKind, statusMessage);
            return;
        }

        try
        {
            savedSettings = CompetitiveSkatingConfigRuntime.ClampAll(request.Settings ?? new CompetitiveSkatingSettingsData());
            SaveSettings(savedSettings);
            BroadcastState("success", BuildSaveStatusMessage());
        }
        catch (Exception exception)
        {
            Plugin.LogError($"Failed to save submitted skating config: {exception}");
            SendState(senderClientId, "error", "The server could not save PakSkatingConfig.json.");
        }
    }

    private static string RunPakImmediate(CompetitiveSkatingConfigProtocol.Request request)
    {
        var draft = CompetitiveSkatingConfigRuntime.Clone(currentSettings!);
        string message;
        bool reload = request.Action == CompetitiveSkatingConfigProtocol.ActionReloadConfig;
        if (reload)
        {
            var config = LoadOrCreateStoredConfig(defaultSettings!, out _);
            applySkatingConfigOnStartup = config.ApplySkatingConfigOnStartup;
            draft = CompetitiveSkatingConfigRuntime.ClampAll(config.Settings ?? defaultSettings!);
            message = BuildReloadStatusMessage();
        }
        else if (request.Action == CompetitiveSkatingConfigProtocol.ActionResetDefaults)
        {
            draft = CompetitiveSkatingConfigRuntime.Clone(defaultSettings!);
            message = BuildDefaultsStatusMessage();
        }
        else
        {
            var definition = CompetitiveSkatingConfigRuntime.FindDefinition(request.SettingId)
                ?? throw new InvalidDataException("Unknown skating setting.");
            if (!float.TryParse(request.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                float.IsNaN(value) || float.IsInfinity(value) ||
                !CompetitiveSkatingConfigRuntime.TrySetValue(draft, definition.Id, value, out float appliedValue))
                throw new InvalidDataException("Invalid value for " + definition.Label + ".");

            string unit = string.IsNullOrEmpty(definition.Unit) ? string.Empty : " " + definition.Unit;
            message = $"{definition.Label} is now {CompetitiveSkatingConfigRuntime.FormatValue(appliedValue, definition.Step)}{unit}. Changes apply server-wide and were saved to PakSkatingConfig.json.";
        }

        CompetitiveSkatingConfigRuntime.ApplySettings(draft);
        currentSettings = draft;
        if (!reload) SaveSettings(draft);
        savedSettings = CompetitiveSkatingConfigRuntime.Clone(draft);
        BroadcastState(reload ? "info" : "success", message);
        return message;
    }

    private static bool EnsureAuthorized(ulong senderClientId)
    {
        if (!ServerConfigManager.CompetitiveSkatingAdminPanelEnabled)
        {
            SendState(senderClientId, "warning", "The skating admin panel is disabled in serverconfig.json.");
            return false;
        }

        if (IsClientAdmin(senderClientId))
        {
            return true;
        }

        SendState(senderClientId, "error", "Only Steam IDs listed in admin_steam_ids.json can edit skating config.");
        return false;
    }

    private static bool IsClientAdmin(ulong clientId)
    {
        return CompanionAdmin.IsListed(PlayerRegistry.GetPlayerByClientId(clientId));
    }

    private static void BroadcastState(string? overrideKind = null, string? overrideMessage = null)
    {
        NetworkManager? networkManager = NetworkManager.Singleton;
        if (networkManager?.CustomMessagingManager == null || !networkManager.IsServer)
        {
            return;
        }

        foreach (ulong clientId in networkManager.ConnectedClientsIds)
        {
            if (panelClients.Contains(clientId))
            {
                if (views.ContainsKey(clientId))
                    DeliverState(networkManager, clientId, new CompetitiveSkatingConfigProtocol.State
                    {
                        ProtocolVersion = CompetitiveSkatingConfigProtocol.CurrentVersion, ValuesChanged = true
                    });
            }
            else if (SkatingPlugins.OplAdapter == null) SendState(clientId, overrideKind, overrideMessage);
        }
    }

    private static void SendState(ulong recipientClientId, string? overrideKind = null, string? overrideMessage = null)
    {
        NetworkManager? networkManager = NetworkManager.Singleton;
        if (networkManager?.CustomMessagingManager == null)
        {
            return;
        }

        CompetitiveSkatingConfigProtocol.State response = BuildState(recipientClientId, overrideKind, overrideMessage);
        // Legacy clients only understand the Pak editor.
        if (SkatingPlugins.OplAdapter != null)
        {
            response.IsModAvailable = response.CanEditSettings = false;
            response.StatusMessage = "Update OPL Companion to edit OPL Skating.";
        }
        DeliverState(networkManager, recipientClientId, response);
    }

    private static void DeliverState(NetworkManager networkManager, ulong recipientClientId, CompetitiveSkatingConfigProtocol.State response)
    {
        string json = JsonConvert.SerializeObject(response);
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        using FastBufferWriter writer = new FastBufferWriter(bytes.Length, Allocator.Temp);
        writer.WriteBytes(bytes);
        networkManager.CustomMessagingManager.SendNamedMessage(
            CompetitiveSkatingConfigProtocol.ServerToClientListener,
            recipientClientId,
            writer,
            NetworkDelivery.ReliableFragmentedSequenced);
    }

    private static CompetitiveSkatingConfigProtocol.State BuildState(
        ulong recipientClientId,
        string? overrideKind,
        string? overrideMessage)
    {
        bool enabled = ServerConfigManager.CompetitiveSkatingAdminPanelEnabled;
        return ReadPanelState(SkatingPlugins.OplAdapter, enabled, enabled && IsClientAdmin(recipientClientId), overrideKind, overrideMessage);
    }

    private static CompetitiveSkatingConfigProtocol.State ReadPanelState(OplSkatingAdapter? opl, bool enabled,
        bool admin, string? overrideKind, string? overrideMessage)
    {
        var state = new CompetitiveSkatingConfigProtocol.State
        {
            AdminPanelEnabled = enabled,
            IsAdmin = enabled && admin,
            ConfigPath = opl == null ? ConfigFileName : OplSkatingAdapter.FileName,
            ApplySkatingConfigOnStartup = opl != null || applySkatingConfigOnStartup,
            StatusKind = overrideKind ?? "info",
            StatusMessage = overrideMessage ?? string.Empty
        };
        try
        {
            if (opl == null && !HasReadySettings())
                throw new InvalidOperationException(string.IsNullOrEmpty(SkatingPlugins.BindingError)
                    ? "No supported skating plugin is available on this server." : SkatingPlugins.BindingError);
            state.Settings = opl?.ReadLive() ?? CompetitiveSkatingConfigRuntime.CaptureCurrentSettings();
            state.Provider = opl == null ? SkatingPlugins.Pak : SkatingPlugins.Opl;
            state.IsModAvailable = true;
            if (opl == null && overrideMessage == null)
            {
                state.StatusKind = statusKind;
                state.StatusMessage = statusMessage;
            }
            state.CompatibilityProfile = opl == null ? CompetitiveSkatingConfigRuntime.CompatibilityProfileName : SkatingPlugins.Opl;
            state.CanEditSettings = state.IsAdmin;
            if (state.CanEditSettings)
            {
                state.EmbeddedConflict = opl != null && SkatingPlugins.EmbeddedActive;
                state.DefaultSettings = opl?.Defaults ?? defaultSettings!;
                try
                {
                    state.SavedSettings = opl?.ReadSaved() ?? savedSettings!;
                    state.SavedAvailable = true;
                }
                catch (Exception error)
                {
                    if (state.StatusKind != "error")
                    {
                        state.StatusKind = "warning";
                        state.StatusMessage = "Cannot read saved settings: " + error.GetBaseException().Message;
                    }
                }
            }
            else
            {
                state.Settings = new CompetitiveSkatingSettingsData();
                state.StatusMessage = state.AdminPanelEnabled ? "Only listed server admins can edit skating settings."
                    : "The skating admin panel is disabled in serverconfig.json.";
            }
        }
        catch (Exception error)
        {
            if (overrideMessage == null) state.StatusMessage = error.GetBaseException().Message;
            if (overrideKind == null) state.StatusKind = "warning";
        }
        return state;
    }

    private static string BuildStartupStatusMessage(string loadMessage, bool applySkatingConfigOnStartup)
    {
        return applySkatingConfigOnStartup
            ? $"{loadMessage} Startup is using PakSkatingConfig.json values."
            : $"{loadMessage} Startup is using CompetitiveSkating defaults because applySkatingConfigOnStartup is false.";
    }

    private static bool HasReadySettings()
    {
        return defaultSettings != null && savedSettings != null && currentSettings != null;
    }

    private static string BuildSubmitStatusMessage()
    {
        return applySkatingConfigOnStartup
            ? "Submitted skating config was applied server-wide. PakSkatingConfig.json was not changed, so restart will still use the saved file values."
            : "Submitted skating config was applied server-wide. PakSkatingConfig.json was not changed, and startup still uses CompetitiveSkating defaults while applySkatingConfigOnStartup is false.";
    }

    private static string BuildSaveStatusMessage()
    {
        return applySkatingConfigOnStartup
            ? "Saved the current draft to PakSkatingConfig.json. Live server values were not changed, and restart will use the saved file values."
            : "Saved the current draft to PakSkatingConfig.json. Live server values were not changed, and startup still uses CompetitiveSkating defaults while applySkatingConfigOnStartup is false.";
    }

    private static string BuildDefaultsStatusMessage()
    {
        return applySkatingConfigOnStartup
            ? "CompetitiveSkating defaults were restored, applied server-wide, and saved to PakSkatingConfig.json."
            : "CompetitiveSkating defaults were restored, applied server-wide, and saved to PakSkatingConfig.json. Startup is still using built-in defaults because applySkatingConfigOnStartup is false.";
    }

    private static string BuildReloadStatusMessage()
    {
        return applySkatingConfigOnStartup
            ? "Reloaded PakSkatingConfig.json and applied it server-wide."
            : "Reloaded PakSkatingConfig.json and applied it server-wide. Startup still uses CompetitiveSkating defaults while applySkatingConfigOnStartup is false.";
    }

    private static string ReadJsonPayload(FastBufferReader reader)
    {
        int remainingBytes = reader.Length - reader.Position;
        if (remainingBytes <= 0)
        {
            return string.Empty;
        }

        byte[] bytes = new byte[remainingBytes];
        for (int index = 0; index < remainingBytes; index++)
        {
            reader.ReadByte(out bytes[index]);
        }

        return Encoding.UTF8.GetString(bytes).Trim();
    }

    private static string GetConfigPath()
    {
        return Path.Combine(ServerFileSystemPaths.GetConfigDirectoryPath(), ConfigFileName);
    }

    private static string GetLegacyConfigPath()
    {
        return ServerFileSystemPaths.GetLegacyContentPath(LegacyConfigFileName);
    }
}
