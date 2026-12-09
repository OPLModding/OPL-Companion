using System;
using HarmonyLib;

namespace OPLServerBanners;

public static class ClientRequirement
{
    internal const string WorkshopId = "3726105987";

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.PropertyGetter(typeof(ServerConfig), nameof(ServerConfig.ClientRequiredModIds)),
            postfix: new HarmonyMethod(typeof(ClientRequirement), nameof(Postfix)));
    }

    private static void Postfix(ref string[] __result)
    {
        if (__result == null)
        {
            __result = new[] { WorkshopId };
            return;
        }

        for (int index = 0; index < __result.Length; index++)
        {
            if (string.Equals(__result[index], WorkshopId, StringComparison.Ordinal))
            {
                return;
            }
        }

        string[] requiredModIds = new string[__result.Length + 1];
        Array.Copy(__result, requiredModIds, __result.Length);
        requiredModIds[requiredModIds.Length - 1] = WorkshopId;
        __result = requiredModIds;
    }
}
