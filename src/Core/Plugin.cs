using System;
using System.Reflection;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using OPLServerBanners.OPLArena;

namespace OPLServerBanners;

public sealed class Plugin : IPuckPlugin
{
    public const string ModName = "OPLServerBanners";
    public const string ModVersion = "1.4.1";
    public const string ModGuid = "doma.oplserverbanners";

    private static readonly Harmony Harmony = new(ModGuid);
    private static readonly string ActiveAssemblyPathKey = $"{ModGuid}.activeAssemblyPath";

    private static bool isActiveInstance;
    private static bool isDuplicateNoop;
    private static string currentAssemblyPath = string.Empty;

    private static readonly System.Collections.Generic.Stack<Action> cleanup = new();

    private static void StartService(Action start, Action stop)
    {
        cleanup.Push(stop);
        start();
    }

    private static bool StopServices()
    {
        bool success = true;
        while (cleanup.Count > 0)
        {
            try { cleanup.Pop()(); }
            catch (Exception error) { success = false; LogError($"Cleanup failed: {error}"); }
        }
        return success;
    }

    public bool OnEnable()
    {
        try
        {
            Log($"Enabling {ModVersion}...");
            currentAssemblyPath = Assembly.GetExecutingAssembly().Location ?? string.Empty;
            if (IsAnotherCopyActive())
            {
                isDuplicateNoop = true;
                isActiveInstance = false;
                Log($"Another copy is already active at '{GetActiveAssemblyPath()}'; skipping enable for '{currentAssemblyPath}'.");
                return true;
            }

            cleanup.Push(Harmony.UnpatchSelf);
            ServerConfigManager.Load();
            if (IsDedicatedServer())
            {
                Log("Dedicated server detected; applying server-side patches.");
                if (ServerConfigManager.RequireWorkshopModForClients)
                {
                    ClientRequirement.Apply(Harmony);
                }
                else
                {
                    Log("Workshop required-mod advertisement is disabled by serverconfig.json.");
                }

                StartService(MessageBoardServer.Initialize, MessageBoardServer.Shutdown);
                StartService(CompetitiveSkatingConfigServer.Initialize, CompetitiveSkatingConfigServer.Shutdown);
                StartService(GoalieDisconnectPauseServer.Initialize, GoalieDisconnectPauseServer.Shutdown);
#if TROPHY_COMMANDS
                StartService(TrophyServer.Initialize, TrophyServer.Shutdown);
#endif
                ApplyServerPatches();
                LogPatchedMethods();
                MarkThisCopyActive();
                return true;
            }

            if (ToasterReskinLoaderCompatibility.IsInstalled())
            {
                Log("Detected ToasterReskinLoader; deferring server browser refresh behavior to it while keeping OPL banner styling enabled.");
            }

            StartService(CompetitiveSkatingConfigServer.Initialize, CompetitiveSkatingConfigServer.Shutdown);
#if TROPHY_COMMANDS
            StartService(TrophyServer.Initialize, TrophyServer.Shutdown);
#endif
            StartService(CompetitiveSkatingConfigClient.Initialize, CompetitiveSkatingConfigClient.Shutdown);
            StartService(SettingsPresetClient.Initialize, SettingsPresetClient.Shutdown);
            StartService(ZoneOverlayClient.Initialize, ZoneOverlayClient.Shutdown);
            StartService(GoalieWarmupPuckTracking.Initialize, GoalieWarmupPuckTracking.Shutdown);
            StartService(GoaliePracticeMenuClient.Initialize, GoaliePracticeMenuClient.Shutdown);
            StartService(MessageBoardClient.Initialize, MessageBoardClient.Shutdown);
            StartService(OPLArenaIntegration.Initialize, OPLArenaIntegration.Shutdown);
#if TROPHY_COMMANDS
            StartService(TrophyClient.Initialize, TrophyClient.Shutdown);
#endif
            cleanup.Push(ServerBrowserBannerStyling.Clear);
            cleanup.Push(ScoreboardStatTextLayout.Clear);
            cleanup.Push(ChatPositionControls.Clear);
            ApplyClientPatches();
            LogPatchedMethods();
            MarkThisCopyActive();
            WatchRequiredWorkshopJoin();
            Log("Enabled.");
            return true;
        }
        catch (Exception exception)
        {
            StopServices();
            ClearActiveCopyIfOwned();
            LogError($"Failed to enable: {exception}");
            return false;
        }
    }

    public bool OnDisable()
    {
        try
        {
            if (isDuplicateNoop)
            {
                isDuplicateNoop = false;
                currentAssemblyPath = string.Empty;
                return true;
            }

            Log("Disabling...");
            bool success = StopServices();
            ClearActiveCopyIfOwned();

            Log("Disabled.");
            return success;
        }
        catch (Exception exception)
        {
            LogError($"Failed to disable: {exception}");
            return false;
        }
    }

    public static bool IsDedicatedServer()
    {
        return ApplicationManager.IsDedicatedGameServer;
    }

    public static void Log(string message)
    {
        Debug.Log($"[{ModName}] {message}");
    }

    public static void LogError(string message)
    {
        Debug.LogError($"[{ModName}] {message}");
    }

    private static void WatchRequiredWorkshopJoin()
    {
        var state = GlobalStateManager.ReconnectionState;
        if (state.Phase != ReconnectionPhase.AwaitingMods ||
            state.ClientRequiredModIds?.Contains(ClientRequirement.WorkshopId) != true ||
            state.PendingEnablingModIds?.Contains(ClientRequirement.WorkshopId) != true)
            return;

        var mod = ModManager.GetModById(ClientRequirement.WorkshopId);
        if (mod == null || !mod.IsCompatible || !string.Equals(
                System.IO.Path.GetFullPath(mod.ContentPath), System.IO.Path.GetDirectoryName(currentAssemblyPath),
                StringComparison.OrdinalIgnoreCase))
            return;

        var listener = new EventListener();
        cleanup.Push(listener.Dispose);
        listener.Subscribe<ReconnectionCancelRequested>(_ => listener.Dispose());
        listener.Subscribe<ModEnableFailed>(_ => listener.Dispose());
        listener.Subscribe<ServerJoinRequested>(_ => listener.Dispose());
        listener.Subscribe<ConnectionRejected>(_ => listener.Dispose());
        listener.Subscribe<ClientConnected>(_ =>
        {
            listener.Dispose();
            try
            {
                var get = AccessTools.Method(typeof(ModManager), "GetModSettings");
                var set = AccessTools.Method(typeof(ModManager), "SetModSettings");
                var original = (ModSettings)get.Invoke(null, new object[] { mod.Id });
                set.Invoke(null, new object[] { mod.Id, new ModSettings(true, original.ForceEnabledVersion) });
            }
            catch (Exception exception)
            {
                LogError($"Failed to save the required mod preference: {exception}");
            }
        });
    }

    private static void ApplyServerPatches()
    {
        GoaliePracticeMenuHotkeys.ApplyServerPatches(Harmony);
        GoalieSpeedCapPatches.ApplyPatches(Harmony);
        GoalieDisconnectPauseServer.ApplyPatches(Harmony);
#if TROPHY_COMMANDS
        TrophyServer.ApplyPatches(Harmony);
#endif
    }

    private static void ApplyClientPatches()
    {
        GoaliePracticeMenuHotkeys.ApplyClientPatches(Harmony);
        GoalieSpeedCapPatches.ApplyPatches(Harmony);
        SettingsPresetPatches.ApplyPatches(Harmony);
        GoalieWarmupPuckTracking.ApplyPatches(Harmony);
        LoadOrder.ApplyPatches(Harmony);
        ServerBrowserBannerStyling.ApplyPatches(Harmony);
        ScoreboardStatTextLayout.ApplyPatches(Harmony);
        ChatPositionControls.ApplyPatches(Harmony);
#if TROPHY_COMMANDS
        TrophyServer.ApplyPatches(Harmony);
#endif
    }

    private static bool IsAnotherCopyActive()
    {
        string? activeAssemblyPath = GetActiveAssemblyPath();
        return !string.IsNullOrWhiteSpace(activeAssemblyPath)
               && !string.Equals(activeAssemblyPath, currentAssemblyPath, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetActiveAssemblyPath()
    {
        return AppDomain.CurrentDomain.GetData(ActiveAssemblyPathKey) as string;
    }

    private static void MarkThisCopyActive()
    {
        AppDomain.CurrentDomain.SetData(ActiveAssemblyPathKey, currentAssemblyPath);
        isActiveInstance = true;
        isDuplicateNoop = false;
    }

    private static void ClearActiveCopyIfOwned()
    {
        if (!isActiveInstance)
        {
            return;
        }

        string? activeAssemblyPath = GetActiveAssemblyPath();
        if (string.Equals(activeAssemblyPath, currentAssemblyPath, StringComparison.OrdinalIgnoreCase))
        {
            AppDomain.CurrentDomain.SetData(ActiveAssemblyPathKey, null);
        }

        isActiveInstance = false;
        currentAssemblyPath = string.Empty;
    }

    private static void LogPatchedMethods()
    {
        var methods = Harmony.GetPatchedMethods()
            .Select(method => new
            {
                Method = method,
                PatchInfo = Harmony.GetPatchInfo(method)
            })
            .Where(entry =>
                entry.PatchInfo != null &&
                (entry.PatchInfo.Prefixes.Any(patch => patch.owner == Harmony.Id) ||
                 entry.PatchInfo.Postfixes.Any(patch => patch.owner == Harmony.Id) ||
                 entry.PatchInfo.Transpilers.Any(patch => patch.owner == Harmony.Id) ||
                 entry.PatchInfo.Finalizers.Any(patch => patch.owner == Harmony.Id)))
            .Select(entry => entry.Method);

        foreach (var method in methods)
        {
            Log($"Patched {method.DeclaringType?.FullName}.{method.Name}");
        }
    }
}
