using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Bagcheck.Core.Shopping;
using Bagcheck.Core.Stock;
using Bagcheck.Game;

namespace Bagcheck.Windows;

/// <summary>The shopping list: what you need, what you have, and what's still missing.</summary>
public sealed class ShoppingListTab(Plugin plugin)
{
    private readonly HashSet<Guid> collapsed = [];
    private string search = "";
    private string lastSearch = "";
    private IReadOnlyList<ItemInfo> results = [];
    private string filter = "";
    private string newGroup = "";
    private bool hideDone;
    private Guid? addTo;
    private Guid? selectedItem;
    private Guid? selectedGroup;
    private bool confirmRemove;
    private bool byWorld;

    // Worked out once per frame and shared by the rows.
    private Dictionary<ItemKey, Holding> holdings = [];
    private IReadOnlyDictionary<ItemKey, Need> needs = new Dictionary<ItemKey, Need>();
    private Dictionary<ItemKey, PriceCheck> prices = [];
    private List<Need> missing = [];

    private ShoppingList List => plugin.Configuration.List;

    private Holding Held(ItemKey key) => holdings.TryGetValue(key, out var holding) ? holding : plugin.Reader.Held(key);

    /// <summary>Selects an entry, for example one just added from the right-click menu.</summary>
    public void Select(Guid id)
    {
        selectedItem = id;
        selectedGroup = null;
        confirmRemove = false;
    }

    public void Draw()
    {
        var list = List;
        if (addTo is { } target && list.Groups.All(g => g.Id != target)) addTo = null;

        Work(list);
        Ui.Problems(plugin.Reader);
        DrawTiles();
        ImGui.Spacing();
        var count = list.Items.Count;
        DrawAddRow(list);
        if (list.Items.Count != count) Work(list);
        DrawToolbar();
        DrawNotices();

        var item = list.Items.FirstOrDefault(i => i.Id == selectedItem);
        var group = item == null ? list.Groups.FirstOrDefault(g => g.Id == selectedGroup) : null;
        // Both editors are two lines in a panel: a heading with buttons, then the fields.
        var scale = ImGuiHelpers.GlobalScale;
        var editor = item != null || group != null ? ImGui.GetFrameHeightWithSpacing() * 2 + 14 * scale : 0;
        using (var child = ImRaii.Child("##list", new Vector2(0, editor > 0 ? -editor - ImGui.GetStyle().ItemSpacing.Y : 0)))
        {
            if (child.Success)
            {
                if (byWorld) DrawRoute();
                else DrawTable(list);
            }
        }
        if (editor == 0) return;

        Theme.Panel(new Vector2(ImGui.GetContentRegionAvail().X, editor));
        ImGui.SetCursorPos(ImGui.GetCursorPos() + new Vector2(10, 8) * scale);
        using var fields = ImRaii.Group();
        if (item != null) DrawItemEditor(list, item);
        else DrawGroupEditor(list, group!);
    }

    private void Work(ShoppingList list)
    {
        holdings = list.Items.Select(i => i.GetKey()).Distinct().ToDictionary(k => k, plugin.Reader.Held);
        needs = ShoppingNeeds.Of(list, key => Held(key).Total);
        missing = needs.Values.Where(n => !n.Done).ToList();
        prices = missing.Select(plugin.Prices.For).OfType<PriceCheck>().ToDictionary(p => p.Key);
    }

    private void DrawTiles()
    {
        var checker = plugin.Prices;
        var fetch = checker.Fetch;
        var width = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 2) / 3;
        var done = needs.Count - missing.Count;

        if (needs.Count == 0) Theme.Tile("Shopping list", "Nothing yet", "", width, Tone.Neutral);
        else if (missing.Count == 0) Theme.Tile("Shopping list", "All done", $"{needs.Count} items", width, Tone.Good, 1);
        else Theme.Tile("Still needed", missing.Count.ToString("N0"), $"of {needs.Count:N0} items", width, Tone.Accent, done / (float)needs.Count);

        ImGui.SameLine();
        var total = Prices.Total(prices.Values);
        if (total.Priced == 0) Theme.Tile("Cost to finish", missing.Count == 0 && needs.Count > 0 ? "0 gil" : "-", "", width, Tone.Neutral);
        else
        {
            Theme.Tile("Cost to finish", $"{total.Cost:N0} gil", total.Priced < missing.Count ? $"for {total.Priced} of {missing.Count}" : "",
                width, Tone.Neutral);
            Ui.Tip(() => $"The cheapest way to buy what's still needed across {checker.DataCentre}, with an estimated " +
                         $"{Prices.EstimatedTax:P0} market tax." + (total.FromNpc > 0 ? $"\n{total.FromNpc} cheaper from an NPC." : "") +
                         "\nPrices move, so treat this as a guide.");
        }

        ImGui.SameLine();
        if (fetch.Running)
            Theme.Tile($"Prices from {checker.DataCentre}", fetch.Stopping ? "Stopping" : "Checking", $"{fetch.Done} of {fetch.Total}", width,
                Tone.Accent, fetch.Done / (float)Math.Max(1, fetch.Total));
        else if (fetch.CheckedAt is { } at)
            Theme.Tile($"Prices from {checker.DataCentre}", $"Checked {Ui.Ago(at)}", "", width, Tone.Neutral);
        else Theme.Tile("Prices", "Not checked", "", width, Tone.Neutral);
    }

    private void DrawToolbar()
    {
        var checker = plugin.Prices;
        if (checker.Fetch.Running)
        {
            using (ImRaii.Disabled(checker.Fetch.Stopping))
                if (ImGui.Button("Stop checking")) checker.Fetch.Cancel();
        }
        else
        {
            using (ImRaii.Disabled(missing.Count == 0 || plugin.CharacterId == 0))
                if (Theme.PrimaryButton("Check prices")) checker.Start(missing);
            Ui.TipAlways(plugin.CharacterId == 0 ? "Log in first, so Bagcheck knows your data centre."
                : missing.Count == 0 ? "Nothing is still needed."
                : $"Ask Universalis for prices across {Worlds.DataCentre} for the {missing.Count} items you still need.");
        }

        ImGui.SameLine(0, 14 * ImGuiHelpers.GlobalScale);
        byWorld = Theme.Segments("view", byWorld ? 1 : 0, "List", "Where to buy") == 1;
        if (byWorld) return;
        ImGui.SameLine(0, 14 * ImGuiHelpers.GlobalScale);
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##filter", "Filter the list", ref filter, 64);
        ImGui.SameLine();
        ImGui.Checkbox("Hide done", ref hideDone);
    }

    /// <summary>What to know before trusting the total, each with the details in its tooltip.</summary>
    private void DrawNotices()
    {
        var first = true;
        void Notice(string text, Tone tone, Func<string> details)
        {
            if (!first) Ui.Flow(Theme.PillWidth(text));
            first = false;
            Theme.Pill(text, tone);
            Ui.Tip(details);
        }
        string Names(IEnumerable<ItemKey> keys) => string.Join("\n", keys.Select(k => "    " + needs[k].Name));

        if (plugin.CharacterId == 0)
        {
            Notice("Not logged in", Tone.Warning, () => "Log in to count what you hold.");
            return;
        }
        var checker = plugin.Prices;
        if (checker.Fetch.Running || checker.Fetch.CheckedAt == null) return;

        if (checker.Elsewhere)
            Notice($"You're on {Worlds.DataCentre}", Tone.Warning, () => $"These prices are from {checker.DataCentre}. Check again for this data centre.");
        var unpriced = missing.Where(n => !prices.ContainsKey(n.Key)).ToList();
        if (unpriced.Count > 0)
            Notice($"{unpriced.Count} not priced", Tone.Bad, () => "Not in the cost to finish:\n" +
                string.Join("\n", unpriced.Take(20).Select(n => $"    {n.Name}: {checker.WhyNot(n.Key)}")) +
                (unpriced.Count > 20 ? $"\n    and {unpriced.Count - 20} more" : ""));
        var few = prices.Values.Where(p => !p.CanFinish).Select(p => p.Key).ToList();
        if (few.Count > 0)
            Notice($"{few.Count} not fully listed", Tone.Warning,
                () => "There aren't enough listings to cover these; the cost counts what is listed.\n" + Names(few));
        var dear = prices.Values.Where(p => p.Dear).Select(p => p.Key).ToList();
        if (dear.Count > 0)
            Notice($"{dear.Count} unusually expensive", Tone.Warning,
                () => "Covering these means buying a listing over ten times the usual price:\n" + Names(dear));
        var old = prices.Values.Where(IsOld).Select(p => p.Key).ToList();
        if (old.Count > 0)
            Notice($"{old.Count} with old data", Tone.Warning,
                () => "Nobody has looked at these on the market for over a day, so the listings may be gone:\n" + Names(old));
        if (plugin.Vendors.Failed)
            Notice("No NPC prices", Tone.Warning, () => "The game's shop data couldn't be read, so NPC vendors aren't compared.");
    }

    private static bool IsOld(PriceCheck check) => !check.NpcIsCheaper && check.Market.Units > 0 &&
        (check.OldestUpload is not { } at || DateTimeOffset.UtcNow - at > TimeSpan.FromDays(1));

    private void DrawAddRow(ShoppingList list)
    {
        var style = ImGui.GetStyle();
        var scale = ImGuiHelpers.GlobalScale;
        float Button(string label) => ImGui.CalcTextSize(label).X + style.FramePadding.X * 2 + style.ItemSpacing.X;
        var combo = list.Groups.Count > 0 ? 180 * scale : 0;
        ImGui.SetNextItemWidth(Math.Max(160 * scale, ImGui.GetContentRegionAvail().X - Button("New group") - Button("Import from Teamcraft") -
                                                     (combo > 0 ? combo + style.ItemSpacing.X : 0)));
        ImGui.InputTextWithHint("##add", "Add an item: name or item id", ref search, 100);
        if (search != lastSearch)
        {
            lastSearch = search;
            results = plugin.Items.Search(search);
        }

        if (list.Groups.Count > 0)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(combo);
            using var choice = ImRaii.Combo("##addTo", "Add to: " + GroupName(list, addTo));
            if (choice.Success)
            {
                if (ImGui.Selectable("No group", addTo == null)) addTo = null;
                foreach (var g in list.Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
                {
                    using var id = ImRaii.PushId(g.Id.ToString());
                    if (ImGui.Selectable(g.Name, addTo == g.Id)) addTo = g.Id;
                }
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("New group")) ImGui.OpenPopup("##newGroup");
        DrawNewGroup(list);
        ImGui.SameLine();
        if (ImGui.Button("Import from Teamcraft")) plugin.OpenImport(null);
        Ui.Tip("Paste a list copied with Teamcraft's \"Copy as text\" button into a new group.");

        if (results.Count == 0) return;
        using var child = ImRaii.Child("##results", new Vector2(0, Math.Min(results.Count, 6) * ImGui.GetFrameHeightWithSpacing() + 4), true);
        if (!child.Success) return;
        foreach (var result in results)
        {
            using var id = ImRaii.PushId((int)result.Id);
            using (ImRaii.Disabled(!result.IsMarketable))
            {
                if (!ImGui.Selectable(result.IsMarketable ? result.Name : $"{result.Name} (can't be bought on the market)")) continue;
            }
            var entry = list.Add(result.Id, result.Name, false, 1, addTo, out _);
            plugin.MarkDirty();
            Select(entry.Id);
            search = lastSearch = "";
            results = [];
            return;
        }
    }

    private void DrawNewGroup(ShoppingList list)
    {
        using var popup = ImRaii.Popup("##newGroup");
        if (!popup.Success) return;
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        var enter = ImGui.InputTextWithHint("##name", "Group name", ref newGroup, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        using var disabled = ImRaii.Disabled(newGroup.Trim().Length == 0);
        if (!Theme.PrimaryButton("Create") && !(enter && newGroup.Trim().Length > 0)) return;
        var group = new ShoppingGroup { Name = newGroup.Trim() };
        list.Groups.Add(group);
        addTo = group.Id;
        newGroup = "";
        plugin.MarkDirty();
        ImGui.CloseCurrentPopup();
    }

    private void DrawTable(ShoppingList list)
    {
        if (list.Items.Count == 0 && list.Groups.Count == 0)
        {
            DrawEmpty("Your list is empty", "Search for an item above, right-click one in your bags and choose\n" +
                                            "\"Add to Shopping List\", or import a list from Teamcraft.");
            return;
        }

        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6, 2) * ImGuiHelpers.GlobalScale);
        // Item names matter more than the price of one when there's little room; it's in the tooltip too.
        var narrow = ImGui.GetContentRegionAvail().X < 740 * ImGuiHelpers.GlobalScale;
        using var table = ImRaii.Table("##shopping", 8,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit);
        if (!table.Success) return;
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("##icon", ImGuiTableColumnFlags.WidthFixed, 24 * scale);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Need", ImGuiTableColumnFlags.WidthFixed, 52 * scale);
        ImGui.TableSetupColumn("Have", ImGuiTableColumnFlags.WidthFixed, 96 * scale);
        ImGui.TableSetupColumn("Still need", ImGuiTableColumnFlags.WidthFixed, 72 * scale);
        ImGui.TableSetupColumn("Each", ImGuiTableColumnFlags.WidthFixed | (narrow ? ImGuiTableColumnFlags.Disabled : 0), 62 * scale);
        ImGui.TableSetupColumn("Cost", ImGuiTableColumnFlags.WidthFixed, 78 * scale);
        ImGui.TableSetupColumn("Where", ImGuiTableColumnFlags.WidthFixed, 108 * scale);
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        Ui.Header("");
        Ui.Header("Item");
        Ui.Header("Need", true);
        Ui.Header("Have");
        Ui.Header("Still need", true);
        Ui.Header("Each", true);
        Ui.Header("Cost", true);
        Ui.Header("Where");

        var rows = list.Items.Where(Visible).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var loose = rows.Where(i => list.GroupOf(i) == null).ToList();
        if (list.Groups.Count == 0)
        {
            DrawRows(list, loose, false);
            return;
        }
        if (loose.Count > 0 && GroupRow(list, null, loose)) DrawRows(list, loose, true);
        foreach (var group in list.Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            var members = rows.Where(i => i.GroupId == group.Id).ToList();
            if (members.Count == 0 && (filter.Length > 0 || hideDone)) continue;
            using var id = ImRaii.PushId(group.Id.ToString());
            if (GroupRow(list, group, members)) DrawRows(list, members, true);
        }
    }

    private bool Visible(ShoppingItem item)
    {
        if (filter.Length > 0 && !item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) && item.ItemId.ToString() != filter)
            return false;
        return !hideDone || !List.IsActive(item) || needs.GetValueOrDefault(item.GetKey()) is not { Done: true };
    }

    private static float RowHeight => 24 * ImGuiHelpers.GlobalScale;

    /// <summary>A group's header row. Returns whether its items are shown.</summary>
    private bool GroupRow(ShoppingList list, ShoppingGroup? group, List<ShoppingItem> members)
    {
        var key = group?.Id ?? Guid.Empty;
        var paused = group is { Active: false };
        ImGui.TableNextRow(ImGuiTableRowFlags.None, RowHeight);
        ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, Theme.BandFill);
        ImGui.TableNextColumn();
        ImGui.TableNextColumn();
        Ui.Middle(RowHeight, ImGui.GetTextLineHeight());
        ImGui.SetNextItemOpen(filter.Length > 0 || !collapsed.Contains(key), ImGuiCond.Always);
        bool open;
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted, paused))
            open = ImGui.TreeNodeEx("##group", ImGuiTreeNodeFlags.NoTreePushOnOpen, group?.Name ?? "No group");
        if (ImGui.IsItemClicked() && filter.Length == 0 && !collapsed.Remove(key)) collapsed.Add(key);

        // Every item in the group, not only the ones a filter leaves showing.
        var all = list.Items.Where(i => list.GroupOf(i) == group).ToList();
        var done = all.Count(i => needs.GetValueOrDefault(i.GetKey()) is { Done: true });
        ImGui.TableSetColumnIndex(3);
        Ui.Cell(RowHeight, paused ? "Paused" : $"{done} of {all.Count} done", Theme.Muted);

        if (group == null) return open;
        ImGui.TableSetColumnIndex(7);
        Ui.Middle(RowHeight, ImGui.GetTextLineHeight());
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize("Edit").X - ImGui.GetStyle().FramePadding.X * 2));
        if (ImGui.SmallButton("Edit"))
        {
            selectedGroup = group.Id;
            selectedItem = null;
            confirmRemove = false;
        }
        return open;
    }

    private void DrawRows(ShoppingList list, List<ShoppingItem> rows, bool indent)
    {
        foreach (var item in rows)
        {
            using var id = ImRaii.PushId(item.Id.ToString());
            var key = item.GetKey();
            var active = list.IsActive(item);
            var need = active ? needs.GetValueOrDefault(key) : null;
            using var muted = ImRaii.PushColor(ImGuiCol.Text, Theme.Muted, !active || need is { Done: true });

            ImGui.TableNextRow(ImGuiTableRowFlags.None, RowHeight);
            ImGui.TableNextColumn();
            Ui.Icon(plugin.Items, item.ItemId, item.HqOnly, 24);

            ImGui.TableNextColumn();
            DrawName(item, indent);

            ImGui.TableNextColumn();
            Ui.Cell(RowHeight, item.Needed.ToString("N0"), right: true);

            ImGui.TableNextColumn();
            Ui.Middle(RowHeight, 16 * ImGuiHelpers.GlobalScale);
            DrawHave(item, Held(key), need);

            ImGui.TableNextColumn();
            DrawStillNeed(need);

            DrawPrice(prices.GetValueOrDefault(key));
        }
    }

    private void DrawName(ShoppingItem item, bool indent)
    {
        var start = ImGui.GetCursorPos();
        if (ImGui.Selectable("##row", selectedItem == item.Id, ImGuiSelectableFlags.SpanAllColumns, new Vector2(0, RowHeight)))
        {
            if (selectedItem == item.Id) selectedItem = null;
            else Select(item.Id);
        }
        ImGui.SetCursorPos(start + new Vector2(indent ? 14 * ImGuiHelpers.GlobalScale : 0, 0));
        Ui.Cell(RowHeight, item.Name);
        if (!item.HqOnly) return;
        ImGui.SameLine();
        ImGui.TextColored(Theme.AccentText, "HQ");
    }

    private static void DrawStillNeed(Need? need)
    {
        if (need == null) Ui.Cell(RowHeight, "paused", Theme.Muted, true);
        else if (need.Done)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - Theme.PillWidth("Done")));
            Ui.Middle(RowHeight, Theme.PillHeight);
            Theme.Pill("Done", Tone.Good);
        }
        else Ui.Cell(RowHeight, need.Short.ToString("N0") + (need.Entries > 1 ? " *" : ""), right: true);
        if (need is { Entries: > 1 })
            Ui.Tip($"* Shared: this item is on your list {need.Entries} times, which together need {need.Needed:N0}.\n" +
                   $"You have {need.Held:N0}, so {need.Short:N0} are missing across all of them.");
    }

    /// <summary>The Each, Cost and Where cells of a row.</summary>
    private void DrawPrice(PriceCheck? check)
    {
        var showEach = ImGui.TableNextColumn(); // hidden when the window is narrow
        if (check == null)
        {
            ImGui.TableNextColumn();
            ImGui.TableNextColumn();
            return;
        }

        string Tip() => Details(check);
        if (check is { NpcIsCheaper: false, Market.Units: 0 })
        {
            ImGui.TableNextColumn();
            ImGui.TableNextColumn();
            Ui.Cell(RowHeight, "None listed", Theme.Warning);
            Ui.Tip(Tip);
            return;
        }

        Vector4? tone = check.Dear ? Theme.Warning : null;
        if (showEach)
        {
            Ui.Cell(RowHeight, (check.NpcIsCheaper ? check.Npc!.Price : decimal.Round(check.Market.UnitCost)).ToString("N0"), tone, true);
            Ui.Tip(Tip);
        }
        ImGui.TableNextColumn();
        Ui.Cell(RowHeight, check.CostToFinish.ToString("N0"), tone, true);
        Ui.Tip(Tip);

        ImGui.TableNextColumn();
        if (check.NpcIsCheaper)
        {
            Ui.Middle(RowHeight, Theme.PillHeight);
            Theme.Pill("NPC", Tone.Info);
        }
        else
        {
            var worlds = check.Market.ByWorld();
            Ui.Cell(RowHeight, Worlds.Name(worlds[0].WorldId) + (worlds.Count > 1 ? $" +{worlds.Count - 1}" : ""),
                check.CanFinish && !IsOld(check) ? null : Theme.Warning);
        }
        Ui.Tip(Tip);
    }

    private string Details(PriceCheck check)
    {
        var lines = new List<string>();
        if (check.Market.Units > 0)
        {
            lines.Add($"Cheapest for {check.Wanted:N0} on {plugin.Prices.DataCentre}: about {check.Market.Cost:N0} gil with tax");
            if (check.Market.Units > check.Wanted) lines.Add($"    buys {check.Market.Units:N0}, as listings only sell whole");
            if (check.Market.Units < check.Wanted) lines.Add($"    only {check.Market.Units:N0} are listed");
            lines.AddRange(check.Market.ByWorld().Select(w => $"    {Worlds.Name(w.WorldId)}: {w.Units:N0} for {w.Cost:N0} gil" +
                (check.Source.WorldUploadedAt(w.WorldId) is { } at ? $" (seen {Ui.Ago(at)})" : "")));
        }
        else
        {
            lines.Add($"Nothing listed on {plugin.Prices.DataCentre}.");
        }
        if (!plugin.Prices.Elsewhere && check.HereWorld > 0)
            lines.Add(check.Here is { } here
                ? $"On {Worlds.Name(check.HereWorld)}, where you are: {here.Units:N0} for about {here.Cost:N0} gil"
                : $"Nothing listed on {Worlds.Name(check.HereWorld)}, where you are.");
        if (check.Median is { } median) lines.Add($"Usually sells for {median:N0} gil (median, before tax)");
        if (check.Npc is { } npc)
            lines.Add($"{npc.Npc} ({npc.Zone}) sells it for {npc.Price:N0} gil each" + (check.NpcIsCheaper ? ", the better buy" : "") +
                      (npc.MorePlaces > 0 ? $"; {npc.MorePlaces} more do too" : ""));
        return string.Join("\n", lines);
    }

    private void DrawHave(ShoppingItem item, Holding holding, Need? need)
    {
        var target = Math.Max(1, need?.Needed ?? item.Needed);
        var have = need?.Held ?? holding.Total;
        var fraction = Math.Clamp((float)have / target, 0f, 1f);
        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 16 * scale);
        var start = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, start + size, ImGui.GetColorU32(ImGuiCol.FrameBg), 4 * scale);
        if (fraction > 0)
            draw.AddRectFilled(start, start + size with { X = Math.Max(4 * scale, size.X * fraction) },
                ImGui.GetColorU32(Theme.Color(need is { Done: true } ? Tone.Good : Tone.Accent) with { W = 0.38f }), 4 * scale);
        var text = need is { Entries: > 1 } ? $"{have:N0} of {target:N0}" : have.ToString("N0");
        draw.AddText(start + (size - ImGui.CalcTextSize(text)) / 2, ImGui.GetColorU32(ImGuiCol.Text), text);
        ImGui.Dummy(size);
        Ui.Tip(() =>
        {
            var lines = holding.Sources.Where(s => s.Quantity > 0 || s.Label == "Bags").Select(s =>
                $"{s.Label}: {s.Quantity:N0}" + (s.SeenAt is { } at ? $" (seen {Ui.Ago(at)})" : "") +
                (s.NotCounted is { } why ? $", not counted: {why}" : ""));
            return (item.HqOnly ? "HQ only.\n" : "Any quality.\n") + string.Join("\n", lines) +
                   (need is { SetAside: > 0 } ? $"\n{need.SetAside:N0} HQ are kept for this item's HQ only entry." : "") +
                   (plugin.Reader.SaddlebagOpen ? "" : "\nThe saddlebag counts as last seen; open it to refresh.");
        });
    }

    /// <summary>What to buy on each world, so a shopping trip can go one world at a time.</summary>
    private void DrawRoute()
    {
        var route = Prices.Route(prices.Values);
        if (route.Count == 0)
        {
            DrawEmpty("Nothing to buy yet", missing.Count == 0 ? "Everything on your list is covered."
                : "Press Check prices, and what to buy on each world shows up here.");
            return;
        }

        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6, 2) * ImGuiHelpers.GlobalScale);
        using var table = ImRaii.Table("##route", 4,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit);
        if (!table.Success) return;
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("##icon", ImGuiTableColumnFlags.WidthFixed, 24 * scale);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Buy", ImGuiTableColumnFlags.WidthFixed, 80 * scale);
        ImGui.TableSetupColumn("Cost", ImGuiTableColumnFlags.WidthFixed, 110 * scale);
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        Ui.Header("");
        Ui.Header("Item");
        Ui.Header("Buy", true);
        Ui.Header("Cost", true);

        foreach (var stop in route)
        {
            ImGui.TableNextRow(ImGuiTableRowFlags.None, RowHeight);
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, Theme.BandFill);
            ImGui.TableNextColumn();
            ImGui.TableNextColumn();
            Ui.Cell(RowHeight, stop.WorldId is { } world ? Worlds.Name(world) : "NPC vendors", Theme.AccentText);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Muted, $"{stop.Items.Count} item{(stop.Items.Count == 1 ? "" : "s")}" +
                                           (stop.WorldId == (int)Worlds.Current ? ", you're here" : ""));
            ImGui.TableNextColumn();
            ImGui.TableNextColumn();
            Ui.Cell(RowHeight, stop.Cost.ToString("N0"), Theme.AccentText, true);

            foreach (var item in stop.Items.OrderBy(i => needs[i.Key].Name, StringComparer.OrdinalIgnoreCase))
            {
                var check = prices[item.Key];
                ImGui.TableNextRow(ImGuiTableRowFlags.None, RowHeight);
                ImGui.TableNextColumn();
                Ui.Icon(plugin.Items, item.Key.ItemId, item.Key.HqOnly, 24);
                ImGui.TableNextColumn();
                Ui.Cell(RowHeight, needs[item.Key].Name + (item.Key.HqOnly ? " (HQ)" : ""));
                Ui.Tip(() => Details(check));
                if (stop.WorldId == null && check.Npc is { } npc)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(Theme.Muted, $"{npc.Npc}, {npc.Zone}");
                }
                ImGui.TableNextColumn();
                Ui.Cell(RowHeight, item.Units.ToString("N0"), right: true);
                ImGui.TableNextColumn();
                Ui.Cell(RowHeight, item.Cost.ToString("N0"), check.Dear ? Theme.Warning : null, true);
            }
        }
    }

    private static void DrawEmpty(string title, string text)
    {
        ImGuiHelpers.ScaledDummy(24);
        WelcomeWindow.Logo(56);
        ImGuiHelpers.ScaledDummy(6);
        Ui.Centered(title);
        using var muted = ImRaii.PushColor(ImGuiCol.Text, Theme.Muted);
        foreach (var line in text.Split('\n')) Ui.Centered(line);
    }

    private void DrawItemEditor(ShoppingList list, ShoppingItem item)
    {
        var info = plugin.Items.Get(item.ItemId);
        Ui.Icon(plugin.Items, item.ItemId, item.HqOnly);
        ImGui.SameLine();
        ImGui.TextUnformatted($"{item.Name}  (#{item.ItemId})");
        ImGui.SameLine();
        if (ImGui.SmallButton("Universalis")) Ui.OpenUrl($"https://universalis.app/market/{item.ItemId}");
        ImGui.SameLine();
        if (ImGui.SmallButton("Close")) selectedItem = null;
        ImGui.SameLine();
        if (!confirmRemove)
        {
            if (Theme.DangerButton("Remove")) confirmRemove = true;
        }
        else
        {
            ImGui.TextColored(Theme.Warning, "Remove it?");
            ImGui.SameLine();
            if (Theme.DangerButton("Yes, remove"))
            {
                list.Items.Remove(item);
                selectedItem = null;
                confirmRemove = false;
                plugin.MarkDirty();
                return;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("Keep")) confirmRemove = false;
        }

        // One line: Needed: [amount]  Group [dropdown]  (HQ only, for items that can be HQ).
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Needed:");
        ImGui.SameLine();
        var needed = item.Needed;
        ImGui.SetNextItemWidth(110 * scale);
        if (ImGui.InputInt("##needed", ref needed))
        {
            item.Needed = Math.Clamp(needed, 1, ShoppingList.MaxNeeded);
            plugin.MarkDirty();
        }

        ImGui.SameLine(0, 16 * scale);
        ImGui.TextUnformatted("Group");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200 * scale);
        using (var combo = ImRaii.Combo("##group", GroupName(list, item.GroupId)))
        {
            if (combo.Success)
            {
                if (ImGui.Selectable("No group", item.GroupId == null))
                {
                    item.GroupId = null;
                    plugin.MarkDirty();
                }
                foreach (var g in list.Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
                {
                    using var gid = ImRaii.PushId(g.Id.ToString());
                    if (!ImGui.Selectable(g.Name, item.GroupId == g.Id)) continue;
                    item.GroupId = g.Id;
                    plugin.MarkDirty();
                }
            }
        }

        if (info is not { CanBeHq: true }) return;
        ImGui.SameLine(0, 16 * scale);
        var hqOnly = item.HqOnly;
        if (ImGui.Checkbox("HQ only", ref hqOnly))
        {
            item.HqOnly = hqOnly;
            plugin.MarkDirty();
        }
        Ui.Tip("Off: HQ and NQ both count, and prices include both.");
    }

    private void DrawGroupEditor(ShoppingList list, ShoppingGroup group)
    {
        var count = list.Items.Count(i => i.GroupId == group.Id);
        ImGui.TextUnformatted($"Group: {group.Name}");
        ImGui.SameLine();
        ImGui.TextDisabled(group.Source == ShoppingGroup.Teamcraft && group.ImportedAt is { } at
            ? $"{count} items, imported from Teamcraft {Ui.Ago(at)}"
            : $"{count} items");
        ImGui.SameLine();
        if (ImGui.SmallButton("Close")) selectedGroup = null;
        ImGui.SameLine();
        if (!confirmRemove)
        {
            if (Theme.DangerButton("Remove group")) confirmRemove = true;
            Ui.Tip("Removes the group and everything in it.");
        }
        else
        {
            ImGui.TextColored(Theme.Warning, $"Remove \"{group.Name}\" and its {count} items?");
            ImGui.SameLine();
            if (Theme.DangerButton("Yes, remove"))
            {
                list.RemoveGroup(group);
                selectedGroup = null;
                confirmRemove = false;
                plugin.MarkDirty();
                return;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("Keep")) confirmRemove = false;
        }

        var name = group.Name;
        ImGui.SetNextItemWidth(240 * ImGuiHelpers.GlobalScale);
        if (ImGui.InputText("Name", ref name, 64) && name.Trim().Length > 0)
        {
            group.Name = name.Trim();
            plugin.MarkDirty();
        }
        ImGui.SameLine();
        var active = group.Active;
        if (ImGui.Checkbox("Active", ref active))
        {
            group.Active = active;
            plugin.MarkDirty();
        }
        Ui.Tip("A paused group stays on the list but isn't counted or price checked.");
        if (group.Source == ShoppingGroup.Teamcraft)
        {
            ImGui.SameLine();
            if (ImGui.Button("Update from Teamcraft")) plugin.OpenImport(group.Id);
            Ui.Tip("Paste the list again to update the amounts.");
        }
    }

    private static string GroupName(ShoppingList list, Guid? id) =>
        id is { } g ? list.Groups.FirstOrDefault(x => x.Id == g)?.Name ?? "No group" : "No group";
}
