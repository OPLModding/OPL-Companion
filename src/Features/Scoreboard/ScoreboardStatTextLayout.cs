using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace OPLServerBanners;

// Client presentation only: native stat values, sorting, row colours and hover
// behaviour remain owned by Puck and any installed reskin.
internal static class ScoreboardStatTextLayout
{
    private static readonly string[] StatColumns = { "ShotsOnGoal", "SavePercentage" };
    private static readonly FieldInfo PlayerRowsField = AccessTools.Field(typeof(UIScoreboard), "playerRows");
    private static readonly Dictionary<VisualElement, TextLayout> OriginalStyles = new();
    private static readonly Dictionary<TableColumn, ColumnLayout> OriginalColumns = new();
    private static readonly Dictionary<VisualElement, TableColumn> CellColumns = new();
    private static readonly List<VisualElement> DetachedElements = new();

    private sealed class TextLayout
    {
        internal StyleEnum<TextAnchor> TextAlign;
        internal StyleEnum<Justify> Justify;
        internal StyleLength Width, MinWidth, PaddingLeft, PaddingRight;
        internal StyleFloat FlexGrow, FlexShrink;
        internal StyleEnum<Position> Position;
        internal StyleEnum<Overflow> Overflow;
        internal StyleTranslate Translate;
    }

    private sealed class ColumnLayout
    {
        internal float Width;
        internal bool Fit;
    }

    internal static void ApplyPatches(Harmony harmony)
    {
        harmony.CreateClassProcessor(typeof(InitializePatch)).Patch();
        harmony.CreateClassProcessor(typeof(RenderPatch)).Patch();
        UIScoreboard? scoreboard = CompanionUI.View<UIScoreboard>();
        if (scoreboard && scoreboard.IsInitialized)
            Apply(scoreboard, PlayerRowsField.GetValue(scoreboard) as TableRows<Player>);
    }

    [HarmonyPatch(typeof(UIScoreboard), "Initialize")]
    private static class InitializePatch
    {
        [HarmonyPostfix]
        private static void Postfix(UIScoreboard __instance, TableRows<Player> ___playerRows)
            => Apply(__instance, ___playerRows);
    }

    [HarmonyPatch(typeof(UIScoreboard), "Render")]
    private static class RenderPatch
    {
        [HarmonyPostfix]
        private static void Postfix(UIScoreboard __instance, TableRows<Player> ___playerRows)
            => Apply(__instance, ___playerRows);
    }

    private static void Remember(VisualElement element)
    {
        if (OriginalStyles.ContainsKey(element)) return;
        IStyle style = element.style;
        OriginalStyles.Add(element, new TextLayout
        {
            TextAlign = style.unityTextAlign, Justify = style.justifyContent,
            Width = style.width, MinWidth = style.minWidth,
            PaddingLeft = style.paddingLeft, PaddingRight = style.paddingRight,
            FlexGrow = style.flexGrow, FlexShrink = style.flexShrink,
            Position = style.position, Overflow = style.overflow, Translate = style.translate
        });
    }

    private static void Center(VisualElement cell, Label? label, float offset)
    {
        if (label == null) return;
        Remember(cell);
        Remember(label);
        cell.style.justifyContent = Justify.Center;
        cell.style.paddingLeft = 0f;
        cell.style.paddingRight = 0f;
        cell.style.overflow = Overflow.Visible;
        // A growing full-width label feeds its size back into native column
        // fitting. Size the label to its text and move header/value together.
        label.style.width = StyleKeyword.Auto;
        label.style.flexGrow = 0f;
        label.style.paddingLeft = 0f;
        label.style.paddingRight = 0f;
        label.style.unityTextAlign = TextAnchor.MiddleCenter;
        label.style.overflow = Overflow.Visible;
        label.style.translate = new Vector3(offset, 0f, 0f);
    }

    private static void Apply(UIScoreboard scoreboard, TableRows<Player>? rows)
    {
        VisualElement? header = scoreboard.View?.Q<VisualElement>("Players")?.Q<VisualElement>("TableHeader");
        if (header == null) return;
        if (scoreboard.View.panel != null) PruneDetached();
        TableColumn? goals = header.Q<TableColumn>("Goals");
        float width = goals != null && goals.Width > 0f ? goals.Width : 64f;
        // Match the established DomaStats layout: equal-width stat columns,
        // with centres shifted to follow the native G/A/P number spacing.
        float offset = -width * 0.4f;
        foreach (string name in StatColumns)
        {
            TableColumn? column = header.Q<TableColumn>(name);
            if (column == null) continue;
            Remember(column);
            if (!OriginalColumns.ContainsKey(column))
                OriginalColumns.Add(column, new ColumnLayout { Width = column.Width, Fit = column.Fit });
            if (column.Width != width) column.Width = width;
            if (column.Fit) column.Fit = false;
            Center(column, column.Q<Label>("TitleLabel"), offset);
            VisualElement? arrow = column.Q<VisualElement>("SortArrow");
            if (arrow != null)
            {
                Remember(arrow);
                arrow.style.position = Position.Absolute;
            }
            if (rows == null) continue;
            IReadOnlyList<Player> players = PlayerRegistry.GetPlayers();
            for (int i = 0; i < players.Count; i++)
            {
                if (!rows.TryGetRow(players[i], out VisualElement row)) continue;
                VisualElement? cell = row.Q<VisualElement>(name);
                if (cell == null) continue;
                Remember(cell);
                CellColumns[cell] = column;
                column.ApplyLayout(cell);
                Center(cell, cell.Q<Label>(), offset);
            }
        }
    }

    private static void PruneDetached()
    {
        DetachedElements.Clear();
        foreach (VisualElement element in OriginalStyles.Keys)
            if (element.panel == null) DetachedElements.Add(element);
        foreach (VisualElement element in DetachedElements)
        {
            OriginalStyles.Remove(element);
            CellColumns.Remove(element);
            if (element is TableColumn column) OriginalColumns.Remove(column);
        }
        DetachedElements.Clear();
    }

    internal static void Clear()
    {
        foreach (KeyValuePair<TableColumn, ColumnLayout> entry in OriginalColumns)
        {
            entry.Key.Width = entry.Value.Width;
            entry.Key.Fit = entry.Value.Fit;
        }
        foreach (KeyValuePair<VisualElement, TableColumn> entry in CellColumns)
            entry.Value.ApplyLayout(entry.Key);
        foreach (KeyValuePair<VisualElement, TextLayout> entry in OriginalStyles)
        {
            IStyle style = entry.Key.style;
            TextLayout original = entry.Value;
            style.unityTextAlign = original.TextAlign;
            style.justifyContent = original.Justify;
            style.width = original.Width;
            style.minWidth = original.MinWidth;
            style.paddingLeft = original.PaddingLeft;
            style.paddingRight = original.PaddingRight;
            style.flexGrow = original.FlexGrow;
            style.flexShrink = original.FlexShrink;
            style.position = original.Position;
            style.overflow = original.Overflow;
            style.translate = original.Translate;
        }
        OriginalStyles.Clear();
        OriginalColumns.Clear();
        CellColumns.Clear();
        DetachedElements.Clear();
    }
}
