using System;
using HarmonyLib;
using UnityEngine;

namespace OPLServerBanners;

[HarmonyPatch(typeof(GlobalStateManager), "UIState", MethodType.Setter)]
internal static class CompanionUI
{
    private static readonly System.Reflection.FieldInfo Current =
        AccessTools.Field(typeof(MonoBehaviourSingleton<UIManager>), "instance");
    private static UIManager? cachedManager;
    private static readonly Action<UIManager> Refresh =
        (Action<UIManager>)AccessTools.Method(typeof(UIManager), "RefreshUIState").CreateDelegate(typeof(Action<UIManager>));

    internal static UIManager Manager => cachedManager ? cachedManager : (cachedManager = (UIManager)Current.GetValue(null));

    private static class CachedView<T> where T : Component
    {
        internal static UIManager? Owner;
        internal static T? Component;
    }

    internal static T? View<T>() where T : Component
    {
        var manager = Manager;
        if (!manager) return null;
        if (CachedView<T>.Owner != manager || !CachedView<T>.Component)
        {
            CachedView<T>.Owner = manager;
            CachedView<T>.Component = manager.GetComponent<T>();
        }
        return CachedView<T>.Component;
    }

    internal static void RefreshInput()
    {
        if (Manager)
            Refresh(Manager);
    }

    private static void Prefix(ref UIState value)
    {
        if (GoaliePracticeMenuUI.IsVisible || CompetitiveSkatingConfigUI.IsVisible || MessageBoardUI.IsVisible)
            value = new UIState { IsMouseRequired = true, IsGameInputBlocked = true, IsClickClaimed = value.IsClickClaimed };
    }
}
