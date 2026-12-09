using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine.InputSystem;

namespace OPLServerBanners;

// Native rebind operations also update the game's action maps and saved controls.
internal static class CompanionInput
{
    private static T Bind<T>(Type owner, string name) where T : Delegate =>
        (T)AccessTools.Method(owner, name).CreateDelegate(typeof(T));

    internal static readonly Action SaveKeyBinds = Bind<Action>(typeof(InputManager), "SaveKeyBinds");
    internal static readonly Action<string, string?, string?> RebindAction =
        Bind<Action<string, string?, string?>>(typeof(InputManager), "RebindAction");
    internal static readonly Action<string, string> SetActionInteractions =
        Bind<Action<string, string>>(typeof(InputManager), "SetActionInteractions");
    internal static readonly Action<UISettings, IReadOnlyDictionary<string, KeyBind>> PaintKeyBinds =
        Bind<Action<UISettings, IReadOnlyDictionary<string, KeyBind>>>(typeof(UISettings), "PaintKeyBinds");
    private static readonly System.Reflection.FieldInfo ActionsField = AccessTools.Field(typeof(InputManager), "inputActions");
    private static readonly System.Reflection.FieldInfo RebindableField = AccessTools.Field(typeof(InputManager), "rebindableInputActions");
    internal static List<InputAction> InputActions => (List<InputAction>)ActionsField.GetValue(null);
    internal static List<InputAction> RebindableInputActions => (List<InputAction>)RebindableField.GetValue(null);
    internal static Dictionary<string, KeyBind> KeyBinds => (Dictionary<string, KeyBind>)InputManager.KeyBinds;
}
