using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace OPLServerBanners;

internal static class SkatingPlugins
{
    internal const string Opl = "OPL Skating";
    internal const string Pak = "PakCompetitiveSkating";
    private static readonly FieldInfo Instance = AccessTools.Field(typeof(BasePlugin<BasePluginState>), "instance");
    private static EventListener? listener;
    private static bool dirty;
    private static object? activeSkater;
    private static PropertyInfo? embeddedActive;
    internal static Type? PakType { get; private set; }
    internal static Type? LocalType => OplAdapter?.PluginType ?? PakType;
    internal static OplSkatingAdapter? OplAdapter { get; private set; }
    internal static string Session { get; private set; } = string.Empty;
    internal static bool EmbeddedActive => embeddedActive?.GetValue(null) is true;
    internal static string BindingError { get; private set; } = string.Empty;

    internal static void Start()
    {
        Stop();
        listener = new EventListener();
        listener.Subscribe<PluginStateChanged>(e => dirty |= e.OldState.IsEnabled != e.NewState.IsEnabled);
        listener.Subscribe<ModStateChanged>(e => dirty |= e.OldState.IsEnabled != e.NewState.IsEnabled);
        dirty = true;
        Refresh();
    }

    internal static void Stop()
    {
        listener?.Dispose();
        listener = null;
        activeSkater = null;
        OplAdapter = null;
        PakType = null;
        embeddedActive = null;
        BindingError = string.Empty;
        Session = Guid.NewGuid().ToString("N");
        dirty = false;
    }

    internal static void Refresh()
    {
        if (!dirty) return;
        dirty = false;
        object? opl = null;
        object? pak = null;
        embeddedActive = null;
        foreach (var entry in ModManager.GetEnabledPlugins().Cast<BasePlugin<BasePluginState>>().Concat(ModManager.GetEnabledMods()))
        {
            object? instance = Instance.GetValue(entry);
            Type? type = instance?.GetType();
            switch (type?.FullName)
            {
                case "OPLSkating.Plugin": opl = instance; break;
                case "PuckCompetitiveSkating.SkatingPlugin": pak = instance; break;
                case "CompetitiveAdjustmentsGameMod":
                    embeddedActive = type.Assembly.GetType("CompetitiveSkatingMod.Skating")?
                        .GetProperty("ServerActive", BindingFlags.Static | BindingFlags.NonPublic);
                    break;
            }
        }
        var selected = opl ?? pak;
        if (ReferenceEquals(selected, activeSkater) && PakType == pak?.GetType()) return;
        activeSkater = selected;
        Session = Guid.NewGuid().ToString("N");
        PakType = pak?.GetType();
        OplAdapter = null;
        BindingError = string.Empty;
        if (opl != null)
        {
            try
            {
                var path = Path.Combine(ServerFileSystemPaths.GetConfigDirectoryPath(), OplSkatingAdapter.FileName);
                OplAdapter = new OplSkatingAdapter(opl.GetType(), path);
            }
            catch (Exception ex)
            {
                BindingError = "Unsupported OPL Skating settings: " + ex.GetBaseException().Message;
            }
        }
        CompetitiveSkatingConfigServer.ProviderChanged();
    }
}
