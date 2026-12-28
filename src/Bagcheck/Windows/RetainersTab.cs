using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Bagcheck.Core.Market;
using Bagcheck.Core.Retainers;
using Bagcheck.Game;

namespace Bagcheck.Windows;

/// <summary>Each retainer's gil and market listings, as last seen, and how the listings compare.</summary>
public sealed class RetainersTab(Plugin plugin)
{
    private readonly HashSet<ulong> expanded = [];
    private string filter = "";
    private bool showInactive = true;

    public void Draw()
    {
        Ui.Problems(plugin.Reader);
        if (plugin.CharacterId == 0)
        {
            ImGui.TextDisabled("Log in to see your retainers.");
            return;
        }

        var store = plugin.Reader.Retainers;
        var records = store.For(plugin.CharacterId);
        if (records.Count == 0)
        {
            ImGuiHelpers.ScaledDummy(24);
            WelcomeWindow.Logo(56);
            ImGuiHelpers.ScaledDummy(6);
            Ui.Centered("No retainers yet");
            using var muted = ImRaii.PushColor(ImGuiCol.Text, Theme.Muted);
            Ui.Centered("Open a summoning bell and Bagcheck will note your retainers and their gil.");
            Ui.Centered("Open a retainer's market to see what it has listed.");
            return;
        }

        var world = Worlds.HomeName;
        var own = store.OwnNames(plugin.CharacterId, Worlds.Home);
        var standings = records.ToDictionary(r => r.RetainerId,
            r => (r.Listings ?? []).Select(l => RetainerView.Compare(l, Market(world, l.ItemId), own)).ToArray());

        DrawTiles(records, standings);
        ImGui.Spacing();
        DrawToolbar(records, world);
        ImGui.Spacing();

        using var child = ImRaii.Child("##retainers");
        if (!child.Success) return;
        foreach (var (record, listingMatched) in RetainerView.Filter(records, filter.Trim(), showInactive))
        {
            using var id = ImRaii.PushId(record.RetainerId.ToString());
            if (!Band(record, standings[record.RetainerId], listingMatched)) continue;
            using var indent = ImRaii.PushIndent(8 * ImGuiHelpers.GlobalScale, false);
            if (record.ListingsChanged)
                ImGui.TextColored(Theme.Warning, $"The bell says {record.MarketCount} are listed now, so some of these have sold or changed. " +
                                                 "Open this retainer's market to refresh.");
            if (record.Listings == null) ImGui.TextDisabled("Open this retainer's market to see its listings.");
            else if (record.Listings.Length == 0) ImGui.TextDisabled("Nothing listed.");
            else DrawListings(record.Listings, standings[record.RetainerId], world);
            ImGui.Spacing();
        }
    }

    private MarketSnapshot? Market(string world, uint itemId) => plugin.ListingPrices.For(world, new(itemId, null));

    private static void DrawTiles(IReadOnlyList<RetainerRecord> records, Dictionary<ulong, Comparison[]> standings)
    {
        var totals = RetainerView.Totals(records);
        var width = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 2) / 3;
        Theme.Tile("Retainers' gil", $"{totals.Gil:N0} gil", "", width, Tone.Neutral);
        Ui.Tip("Updated whenever you open a summoning bell.");
        ImGui.SameLine();
        Theme.Tile("On the market", totals.Listed.ToString("N0"), $"of {totals.Slots} slots, {totals.Active} active retainers", width, Tone.Accent,
            totals.Slots == 0 ? 0 : totals.Listed / (float)totals.Slots);
        Ui.Tip("Counted whenever you open a summoning bell, and each retainer's listings when you open its market.");
        ImGui.SameLine();
        var all = records.Where(r => r.Available).SelectMany(r => standings[r.RetainerId]).ToList();
        var undercut = all.Count(c => c.Standing == Standing.Undercut);
        if (all.All(c => c.Standing == Standing.Unknown)) Theme.Tile("Undercut", "Not checked", "", width, Tone.Neutral);
        else if (undercut == 0) Theme.Tile("Undercut", "None", "", width, Tone.Good);
        else Theme.Tile("Undercut", undercut.ToString("N0"), $"of {all.Count} listings", width, Tone.Warning);
    }

    private void DrawToolbar(IReadOnlyList<RetainerRecord> records, string world)
    {
        var prices = plugin.ListingPrices;
        var items = records.Where(r => r.Available).SelectMany(r => r.Listings ?? []).Select(l => l.ItemId).Distinct().ToList();
        if (prices.Running)
        {
            using (ImRaii.Disabled(prices.Stopping))
                if (ImGui.Button("Stop checking")) prices.Cancel();
        }
        else
        {
            using (ImRaii.Disabled(items.Count == 0 || world.Length == 0))
                if (Theme.PrimaryButton("Check prices")) prices.Start(items.Select(i => new MarketRequest(i, null)), world);
            Ui.TipAlways(items.Count == 0
                ? "Nothing listed yet. Open your retainers' markets first."
                : $"Ask Universalis for the current listings on {world} of everything your retainers are selling.");
        }
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(prices.Running ? $"{prices.Done} of {prices.Total}" : prices.CheckedAt is { } at ? $"checked {Ui.Ago(at)}" : "not checked");
        if (!prices.Running && prices.FailureCount > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(Theme.Bad, $"{prices.FailureCount} failed");
            Ui.Tip(() => string.Join("\n", prices.Failures.Take(20).Select(f =>
                $"{plugin.Items.Get(f.Request.ItemId)?.Name ?? $"#{f.Request.ItemId}"}: {f.Reason}")));
        }

        ImGui.SameLine(0, 14 * ImGuiHelpers.GlobalScale);
        ImGui.SetNextItemWidth(180 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##retainerFilter", "Find a retainer or item", ref filter, 64);
        ImGui.SameLine();
        ImGui.Checkbox("Show inactive", ref showInactive);
        ImGui.SameLine();
        var anyOpen = records.Any(r => expanded.Contains(r.RetainerId));
        if (!ImGui.Button(anyOpen ? "Collapse all" : "Expand all")) return;
        if (anyOpen) expanded.Clear();
        else foreach (var r in records) expanded.Add(r.RetainerId);
    }

    /// <summary>A retainer's own row, which opens to its listings. Returns whether it's open.</summary>
    private bool Band(RetainerRecord record, Comparison[] standings, bool listingMatched)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 30 * scale);
        var start = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        if (ImGui.InvisibleButton("##band", size) && record.Available && !listingMatched && !expanded.Remove(record.RetainerId))
            expanded.Add(record.RetainerId);
        var open = record.Available && (listingMatched || expanded.Contains(record.RetainerId));
        draw.AddRectFilled(start, start + size, record.Available && ImGui.IsItemHovered() ? ImGui.GetColorU32(ImGuiCol.HeaderHovered) : Theme.BandFill, 5 * scale);
        Ui.Tip(!record.Available ? "This retainer isn't in use."
            : record.ListingsSeenAt is { } seen ? $"Listings seen {Ui.Ago(seen)}."
            : "Listings not seen yet: open this retainer's market once.");

        var textY = (size.Y - ImGui.GetTextLineHeight()) / 2;
        var normal = record.Available ? ImGui.GetColorU32(ImGuiCol.Text) : ImGui.GetColorU32(Theme.Muted);
        void Text(float x, string text, uint color) => draw.AddText(start + new Vector2(x, textY), color, text);

        if (record.Available)
        {
            var arrow = start + new Vector2(14 * scale, size.Y / 2);
            var r = 4 * scale;
            if (open) draw.AddTriangleFilled(arrow + new Vector2(-r, -r * 0.6f), arrow + new Vector2(r, -r * 0.6f), arrow + new Vector2(0, r * 0.8f), normal);
            else draw.AddTriangleFilled(arrow + new Vector2(-r * 0.6f, -r), arrow + new Vector2(r * 0.8f, 0), arrow + new Vector2(-r * 0.6f, r), normal);
        }
        Text(28 * scale, record.Name, normal);

        // Laid out from the right: how the listings stand, slots in use, gil.
        var bar = new Vector2(110 * scale, 14 * scale);
        var barX = size.X - 130 * scale - bar.X;
        var gil = record.Gil.ToString("N0") + " gil";
        Text(barX - 20 * scale - ImGui.CalcTextSize(gil).X, gil, normal);
        if (record.Available)
        {
            var barStart = start + new Vector2(barX, (size.Y - bar.Y) / 2);
            draw.AddRectFilled(barStart, barStart + bar, ImGui.GetColorU32(ImGuiCol.FrameBgHovered), 4 * scale);
            if (record.Listed > 0)
                draw.AddRectFilled(barStart, barStart + bar with { X = bar.X * Math.Min(1, record.Listed / 20f) },
                    ImGui.GetColorU32(Theme.AccentText with { W = 0.45f }), 4 * scale);
            var label = $"{record.Listed} / 20";
            draw.AddText(barStart + (bar - ImGui.CalcTextSize(label)) / 2, normal, label);
        }

        var undercut = standings.Count(c => c.Standing == Standing.Undercut);
        var (status, tone) = !record.Available ? ("Inactive", Tone.Neutral)
            : record.Listings == null ? ("Not seen", Tone.Neutral)
            : record.ListingsChanged ? ("Changed", Tone.Warning)
            : undercut > 0 ? ($"{undercut} undercut", Tone.Warning)
            : standings.Length > 0 && standings.All(c => c.Standing == Standing.Lowest) ? ("All lowest", Tone.Good)
            : ("", Tone.Neutral);
        if (status.Length > 0)
        {
            var after = ImGui.GetCursorPos();
            ImGui.SetCursorScreenPos(start + new Vector2(size.X - 10 * scale - Theme.PillWidth(status), (size.Y - Theme.PillHeight) / 2));
            Theme.Pill(status, tone);
            ImGui.SetCursorPos(after);
        }
        return open;
    }

    private void DrawListings(RetainerListing[] listings, Comparison[] standings, string world)
    {
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6, 2) * ImGuiHelpers.GlobalScale);
        using var table = ImRaii.Table("##listings", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit);
        if (!table.Success) return;
        var scale = ImGuiHelpers.GlobalScale;
        var row = 24 * scale;
        ImGui.TableSetupColumn("##icon", ImGuiTableColumnFlags.WidthFixed, 24 * scale);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 46 * scale);
        ImGui.TableSetupColumn("Each", ImGuiTableColumnFlags.WidthFixed, 86 * scale);
        ImGui.TableSetupColumn("Total", ImGuiTableColumnFlags.WidthFixed, 100 * scale);
        ImGui.TableSetupColumn("Market", ImGuiTableColumnFlags.WidthFixed, 150 * scale);
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        Ui.Header("");
        Ui.Header("Item");
        Ui.Header("Qty", true);
        Ui.Header("Each", true);
        Ui.Header("Total", true);
        Ui.Header("Market");

        for (var i = 0; i < listings.Length; i++)
        {
            var listing = listings[i];
            var comparison = standings[i];
            ImGui.TableNextRow(ImGuiTableRowFlags.None, row);
            ImGui.TableNextColumn();
            Ui.Icon(plugin.Items, listing.ItemId, listing.Hq, 24);
            ImGui.TableNextColumn();
            Ui.Cell(row, listing.Name);
            if (listing.Hq)
            {
                ImGui.SameLine();
                ImGui.TextColored(Theme.AccentText, "HQ");
            }
            ImGui.TableNextColumn();
            Ui.Cell(row, listing.Quantity.ToString("N0"), right: true);
            ImGui.TableNextColumn();
            Ui.Cell(row, listing.UnitPrice.ToString("N0"), right: true);
            ImGui.TableNextColumn();
            Ui.Cell(row, (listing.UnitPrice * (ulong)listing.Quantity).ToString("N0"), right: true);
            ImGui.TableNextColumn();
            Ui.Middle(row, Theme.PillHeight);
            Theme.Pill(comparison.ToString(), comparison.Standing switch
            {
                Standing.Lowest => Tone.Good,
                Standing.Undercut => Tone.Warning,
                _ => Tone.Neutral,
            });
            Ui.Tip(() => MarketTip(listing, comparison, world));
        }
    }

    private string MarketTip(RetainerListing listing, Comparison comparison, string world)
    {
        if (Market(world, listing.ItemId) is not { } market)
            return plugin.ListingPrices.FailureOf(new(listing.ItemId, null)) ?? "Press Check prices to compare.";
        if (market.UploadedAt is not { } uploaded) return $"Nobody has uploaded this item's listings on {world} yet, so there's nothing to compare.";
        var quality = listing.Hq ? "HQ" : "NQ";
        return (comparison.Cheapest is { } cheapest
            ? $"Cheapest other {quality} listing on {world}: {cheapest:N0} gil."
            : $"No other {quality} listings on {world}.") + $"\nUniversalis last saw this market {Ui.Ago(uploaded)}.";
    }
}
