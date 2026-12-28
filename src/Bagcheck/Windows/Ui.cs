using System;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Bagcheck.Game;

namespace Bagcheck.Windows;

/// <summary>Small drawing helpers shared by the windows.</summary>
internal static class Ui
{
    public static void Tip(string text)
    {
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }

    /// <summary>For a tooltip that takes some building, which then only happens while it's showing.</summary>
    public static void Tip(Func<string> text)
    {
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text());
    }

    /// <summary>Moves down so something <paramref name="height"/> tall sits in the middle of a table row.</summary>
    public static void Middle(float rowHeight, float height) =>
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Math.Max(0, (rowHeight - height) / 2));

    /// <summary>A line of text in the middle of a table row, against the right edge of its cell for numbers.</summary>
    public static void Cell(float rowHeight, string text, Vector4? color = null, bool right = false)
    {
        Middle(rowHeight, ImGui.GetTextLineHeight());
        if (right) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X));
        if (color is { } c) ImGui.TextColored(c, text);
        else ImGui.TextUnformatted(text);
    }

    /// <summary>A column heading over right-aligned numbers.</summary>
    public static void Header(string text, bool right = false)
    {
        ImGui.TableNextColumn();
        if (right) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X));
        ImGui.TextColored(Theme.Muted, text);
    }

    /// <summary>Goes on along the line if there's room for something this wide, or else to the next one.</summary>
    public static void Flow(float width)
    {
        var next = ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width;
        if (next < ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X) ImGui.SameLine();
    }

    /// <summary>Anything wrong with reading or saving what you hold.</summary>
    public static void Problems(GameReader reader)
    {
        foreach (var problem in new[] { reader.Problem, reader.Stock.Problem, reader.Retainers.Problem })
            if (problem != null)
                using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.Text, Theme.Bad)) ImGui.TextWrapped(problem);
    }

    /// <summary>Like <see cref="Tip(string)"/>, but also shows on a disabled control.</summary>
    public static void TipAlways(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(text);
    }

    public static void Icon(ItemCatalog items, uint itemId, bool hq, float size = 22)
    {
        var scaled = new Vector2(size, size) * ImGuiHelpers.GlobalScale;
        if (items.Get(itemId) is { } info &&
            Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(info.Icon, hq)).GetWrapOrDefault() is { } texture)
            ImGui.Image(texture.Handle, scaled);
        else
            ImGui.Dummy(scaled);
    }

    public static string Ago(DateTimeOffset time)
    {
        var age = DateTimeOffset.UtcNow - time;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{age.TotalMinutes:0} min ago"
            : age.TotalDays < 1 ? $"{age.TotalHours:0} h ago"
            : $"{age.TotalDays:0} d ago";
    }

    public static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Couldn't open {url}");
        }
    }

    public static void Centered(string text)
    {
        var width = ImGui.CalcTextSize(text).X;
        ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2) + ImGui.GetCursorPosX());
        ImGui.TextUnformatted(text);
    }
}
