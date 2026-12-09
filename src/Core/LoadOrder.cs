using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

namespace OPLServerBanners;

[HarmonyPatch(typeof(ServerBrowserManager), "PingEndPoints")]
public static class LoadOrder
{
    // The stock browser only knows ip:port before preview data arrives, so priority
    // has to be keyed by endpoint rather than server name.
    private static readonly Dictionary<string, int> PreferredServerPriority = new(StringComparer.OrdinalIgnoreCase)
    {
        ["139.99.209.165:20004"] = 0,
        ["139.99.209.165:20002"] = 1,
        ["139.99.209.165:20006"] = 2,
        ["139.99.209.165:20000"] = 3,
        // Add more exact endpoint matches here as ip:port.
        // Host labels such as "ARMA:27002" will only match if the browser
        // receives that exact endpoint string before preview data loads.
    };

    public static void ApplyPatches(Harmony harmony) => harmony.CreateClassProcessor(typeof(LoadOrder)).Patch();

    private static void Prefix(ref EndPoint[] endPoints)
    {
        if (ToasterReskinLoaderCompatibility.IsInstalled() || endPoints.Length < 2)
            return;

        // Puck reverses this array when it queues pings. Keep its order among ordinary servers.
        endPoints = endPoints.OrderByDescending(endpoint =>
            PreferredServerPriority.TryGetValue($"{endpoint.ipAddress}:{endpoint.port}", out int priority)
                ? priority : int.MaxValue).ToArray();
    }
}
