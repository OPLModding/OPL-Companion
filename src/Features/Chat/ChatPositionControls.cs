using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;

namespace OPLServerBanners;

internal static class ChatPositionControls
{
    // Share the existing Extra UI Options preferences and preset entries.
    private const string HorizontalKey = "ChatHorizontal";
    private const string VerticalKey = "ChatVertical";
    private const string HorizontalRow = "OPLChatXRow";
    private const string VerticalRow = "OPLChatYRow";
    private static VisualElement? settingsRoot;
    private static Slider? horizontalSlider;
    private static Slider? verticalSlider;
    private static VisualElement? chat;
    private static Layout? original;

    private sealed class Layout
    {
        internal StyleEnum<Position> Position;
        internal StyleLength Left, Right, Top, Bottom;
        internal StyleTranslate Translate;
        internal StyleTransformOrigin Origin;
    }

    internal static bool IsPositionPreference(string key) => key == HorizontalKey || key == VerticalKey;

    internal static void ApplyPatches(Harmony harmony)
    {
        harmony.CreateClassProcessor(typeof(SettingsInitializePatch)).Patch();
        harmony.CreateClassProcessor(typeof(SettingsRenderPatch)).Patch();
        harmony.CreateClassProcessor(typeof(ChatInitializePatch)).Patch();
        harmony.CreateClassProcessor(typeof(ChatRenderPatch)).Patch();

        UISettings? settings = CompanionUI.View<UISettings>();
        if (settings != null && settings.IsInitialized) Inject(settings);
        UIChat? current = CompanionUI.View<UIChat>();
        if (current != null && current.IsInitialized) BindChat(current.View.Q("Chat"));
    }

    private static float Read(string key)
    {
        float value = PlayerPrefs.GetFloat(key, 0f);
        return float.IsNaN(value) || float.IsInfinity(value) ? 0f : Mathf.Clamp(value, 0f, 100f);
    }

    internal static void Refresh()
    {
        horizontalSlider?.SetValueWithoutNotify(Read(HorizontalKey));
        verticalSlider?.SetValueWithoutNotify(Read(VerticalKey));
        ApplyPosition();
    }

    private static void SetPosition(string key, float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            Refresh();
            return;
        }
        PlayerPrefs.SetFloat(key, Mathf.Clamp(value, 0f, 100f));
        PlayerPrefs.Save();
        Refresh();
    }

    private static void Inject(UISettings settings)
    {
        VisualElement? root = settings.View;
        VisualElement? scaleRow = root?.Q("ChatScaleSlider");
        if (root == null || scaleRow?.parent == null) return;
        if (!ReferenceEquals(settingsRoot, root))
        {
            RemoveRows();
            settingsRoot = root;
        }

        if (root.Q(HorizontalRow) == null)
        {
            horizontalSlider = AddSlider(scaleRow, scaleRow, HorizontalRow, "CHAT X", HorizontalKey,
                "Horizontal chat position: 0 = left, 100 = right");
        }
        VisualElement? xRow = root.Q(HorizontalRow);
        if (xRow != null && root.Q(VerticalRow) == null)
        {
            verticalSlider = AddSlider(scaleRow, xRow, VerticalRow, "CHAT Y", VerticalKey,
                "Vertical chat position: 0 = top, 100 = bottom");
        }
        Refresh();
    }

    private static Slider AddSlider(VisualElement template, VisualElement anchor, string name,
        string title, string preference, string tooltip)
    {
        VisualElement row = new() { name = name, tooltip = tooltip };
        CopyClasses(template, row);
        row.style.flexDirection = FlexDirection.Row;
        row.style.alignItems = Align.Center;
        row.style.justifyContent = Justify.SpaceBetween;
        row.style.minHeight = 48f;

        Label label = new(title);
        CopyClasses(template.Q<Label>(), label);
        label.style.flexGrow = 1f;
        row.Add(label);

        Slider slider = new(0f, 100f)
        {
            name = name + "Slider",
            showInputField = true,
            tooltip = tooltip
        };
        Slider? nativeSlider = template as Slider ?? template.Q<Slider>();
        CopyClasses(nativeSlider, slider);
        slider.style.width = Length.Percent(50f);
        slider.style.minWidth = 160f;
        slider.style.flexShrink = 1f;
        CopySliderParts(nativeSlider, slider);
        slider.RegisterCallback<AttachToPanelEvent>(_ => CopySliderParts(nativeSlider, slider));
        slider.SetValueWithoutNotify(Read(preference));
        slider.RegisterValueChangedCallback(change => SetPosition(preference, change.newValue));
        row.Add(slider);
        VisualElement parent = anchor.parent;
        parent.Insert(parent.IndexOf(anchor) + 1, row);
        return slider;
    }

    private static void CopyClasses(VisualElement? source, VisualElement target)
    {
        if (source == null) return;
        foreach (string className in source.GetClasses()) target.AddToClassList(className);
    }

    private static void CopySliderParts(Slider? source, Slider target)
    {
        if (source == null) return;
        foreach (string className in new[]
        {
            "unity-base-field__input", "unity-base-slider__tracker", "unity-base-slider__dragger",
            "unity-base-slider__dragger-border", "unity-base-slider__text-field", "unity-text-field__input"
        })
        {
            VisualElement? part = target.Q(className: className);
            if (part != null) CopyClasses(source.Q(className: className), part);
        }
    }

    private static void BindChat(VisualElement? element)
    {
        if (element == null) return;
        if (!ReferenceEquals(chat, element))
        {
            RestoreChat();
            chat = element;
            IStyle style = element.style;
            original = new Layout
            {
                Position = style.position, Left = style.left, Right = style.right,
                Top = style.top, Bottom = style.bottom,
                Translate = style.translate, Origin = style.transformOrigin
            };
        }
        ApplyPosition();
    }

    private static void ApplyPosition()
    {
        if (chat == null) return;
        float x = Read(HorizontalKey);
        float y = Read(VerticalKey);
        IStyle style = chat.style;
        style.position = Position.Absolute;
        style.right = StyleKeyword.Auto;
        style.bottom = StyleKeyword.Auto;
        style.left = Length.Percent(x);
        style.top = Length.Percent(y);
        // Match Puck's minimap anchoring: the chosen point on the chat follows
        // the same point on its parent, including at non-default chat/UI scales.
        // This avoids placing the left/top edge off-screen at 100 percent.
        style.translate = new Translate(Length.Percent(-x), Length.Percent(-y));
        style.transformOrigin = new TransformOrigin(Length.Percent(x), Length.Percent(y));
    }

    private static void RestoreChat()
    {
        if (chat != null && original != null)
        {
            IStyle style = chat.style;
            style.position = original.Position;
            style.left = original.Left;
            style.right = original.Right;
            style.top = original.Top;
            style.bottom = original.Bottom;
            style.translate = original.Translate;
            style.transformOrigin = original.Origin;
        }
        chat = null;
        original = null;
    }

    private static void RemoveRows()
    {
        settingsRoot?.Q(HorizontalRow)?.RemoveFromHierarchy();
        settingsRoot?.Q(VerticalRow)?.RemoveFromHierarchy();
        settingsRoot = null;
        horizontalSlider = null;
        verticalSlider = null;
    }

    internal static void Clear()
    {
        RemoveRows();
        RestoreChat();
    }

    [HarmonyPatch(typeof(UISettings), "Initialize")]
    private static class SettingsInitializePatch
    {
        [HarmonyPostfix]
        private static void Postfix(UISettings __instance) => Inject(__instance);
    }

    [HarmonyPatch(typeof(UISettings), "Render")]
    private static class SettingsRenderPatch
    {
        [HarmonyPostfix]
        private static void Postfix() => Refresh();
    }

    [HarmonyPatch(typeof(UIChat), "Initialize")]
    private static class ChatInitializePatch
    {
        [HarmonyPostfix, HarmonyPriority(Priority.Last)]
        private static void Postfix(VisualElement ___chat) => BindChat(___chat);
    }

    [HarmonyPatch(typeof(UIChat), "Render")]
    private static class ChatRenderPatch
    {
        [HarmonyPostfix, HarmonyPriority(Priority.Last)]
        private static void Postfix(VisualElement ___chat) => BindChat(___chat);
    }
}
