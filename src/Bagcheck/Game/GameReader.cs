using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Game.Inventory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Bagcheck.Core.Retainers;
using Bagcheck.Core.Shopping;
using Bagcheck.Core.Stock;

namespace Bagcheck.Game;

/// <summary>
/// Reads what the game already has loaded, once a second and faster while a retainer or the saddlebag is open: your bags
/// and crystals, the saddlebag, the retainer list, and the inventory and listings of a retainer you have open. It never
/// opens a window or asks the game for anything.
/// </summary>
public sealed class GameReader
{
    private static readonly TimeSpan ReadEvery = TimeSpan.FromSeconds(1);

    // Items move while these are open, and the last move before closing them has to be seen.
    private static readonly TimeSpan ReadEveryWhileOpen = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RetryAfterError = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(10);

    private static readonly GameInventoryType[] BagTypes =
        [GameInventoryType.Inventory1, GameInventoryType.Inventory2, GameInventoryType.Inventory3, GameInventoryType.Inventory4];

    private static readonly (InventoryType Native, GameInventoryType Dalamud)[] RetainerPages =
    [
        (InventoryType.RetainerPage1, GameInventoryType.RetainerPage1), (InventoryType.RetainerPage2, GameInventoryType.RetainerPage2),
        (InventoryType.RetainerPage3, GameInventoryType.RetainerPage3), (InventoryType.RetainerPage4, GameInventoryType.RetainerPage4),
        (InventoryType.RetainerPage5, GameInventoryType.RetainerPage5), (InventoryType.RetainerPage6, GameInventoryType.RetainerPage6),
        (InventoryType.RetainerPage7, GameInventoryType.RetainerPage7),
    ];

    private readonly Plugin plugin;
    private readonly RetainerVisit visit = new();
    private readonly RosterGuard rosters = new();
    private readonly SaddlebagGuard saddlebag = new();
    private readonly Dictionary<ItemKey, Holding> held = [];
    private StockOptions? heldOptions;
    private (ulong Retainer, RetainerListing[] Listings) lastListings = (0, []);
    private DateTimeOffset nextRead;
    private DateTimeOffset nextSave;

    public GameReader(Plugin plugin)
    {
        this.plugin = plugin;
        var folder = Plugin.PluginInterface.GetPluginConfigDirectory();
        Retainers = new RetainerStore(Path.Combine(folder, "retainers.json"));
        Stock = new StockStore(Path.Combine(folder, "stock.json"));
    }

    public RetainerStore Retainers { get; }
    public StockStore Stock { get; }
    public ulong CharacterId { get; private set; }
    public StockItem[] Bags { get; private set; } = [];
    public StockItem[] Crystals { get; private set; } = [];

    /// <summary>The saddlebag is open right now, so its count is live rather than remembered.</summary>
    public bool SaddlebagOpen { get; private set; }

    /// <summary>Set while reading is failing, so the counts shown may be old.</summary>
    public string? Problem { get; private set; }

    /// <summary>Worked out once per reading, as the windows ask for every item every frame.</summary>
    public Holding Held(ItemKey key)
    {
        var options = plugin.Configuration.GetStockOptions();
        if (options != heldOptions)
        {
            held.Clear();
            heldOptions = options;
        }
        if (!held.TryGetValue(key, out var holding))
            held[key] = holding = StockCount.Of(key, Bags, Crystals, Stock.For(CharacterId), options, DateTimeOffset.UtcNow);
        return holding;
    }

    public void Update()
    {
        var character = plugin.CharacterId;
        if (character != CharacterId)
        {
            CloseRetainer();
            CharacterId = character;
            saddlebag.CharacterChanged();
            held.Clear();
            Bags = [];
            Crystals = [];
            SaddlebagOpen = false;
            Problem = null;
            nextRead = default;
        }

        var now = DateTimeOffset.UtcNow;
        if (character == 0 || now < nextRead) return;

        try
        {
            Read(now);
            Problem = null;
            nextRead = now + (visit.RetainerId != 0 || SaddlebagOpen ? ReadEveryWhileOpen : ReadEvery);
        }
        catch (Exception ex)
        {
            Problem = "Couldn't read your bags and retainers, so counts may be old. Trying again shortly. " + ex.Message;
            Plugin.Log.Error(ex, "Reading game data failed");
            nextRead = now + RetryAfterError;
        }
        held.Clear();

        if (now >= nextSave) Save();
    }

    public void Save()
    {
        if (Retainers.Dirty) Retainers.Save();
        if (Stock.Dirty) Stock.Save();
        nextSave = DateTimeOffset.UtcNow + SaveEvery;
    }

    private unsafe void Read(DateTimeOffset now)
    {
        Bags = Totals(BagTypes.SelectMany(Items));
        Crystals = Totals(Items(GameInventoryType.Crystals));
        ReadSaddlebag();

        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady || !ReadRoster(manager)) { CloseRetainer(); return; }

        var agent = AgentRetainer.Instance();
        if (agent == null || !agent->IsAgentActive()) { CloseRetainer(); return; }
        var retainer = manager->GetActiveRetainer();
        if (retainer == null || retainer->RetainerId == 0) { CloseRetainer(); return; }

        if (visit.RetainerId != retainer->RetainerId) CloseRetainer();
        // Give a retainer switch a second to settle before trusting what's loaded.
        if (!visit.Open(retainer->RetainerId, now)) return;
        ReadRetainerStock(retainer, now);
        ReadListings(retainer->RetainerId);
    }

    private void CloseRetainer()
    {
        if (visit.Unsettled) Stock.MarkUnsettled(CharacterId, visit.RetainerId);
        visit.Close();
    }

    /// <summary>Returns false if the list isn't complete, or is another character's.</summary>
    private unsafe bool ReadRoster(RetainerManager* manager)
    {
        var roster = new List<(ulong, string, bool, uint, int)>();
        for (uint i = 0; i < manager->GetRetainerCount(); i++)
        {
            var retainer = manager->GetRetainerBySortedIndex(i);
            // A half-loaded list is skipped until it's complete.
            if (retainer == null || retainer->RetainerId == 0 || string.IsNullOrWhiteSpace(retainer->NameString)) return false;
            roster.Add((retainer->RetainerId, retainer->NameString, retainer->Available, retainer->Gil, retainer->MarketItemCount));
        }
        var ids = roster.Select(r => r.Item1).ToHashSet();
        if (ids.Count == 0 || !rosters.Accept(CharacterId, ids)) return false;
        Retainers.UpdateRoster(CharacterId, Worlds.Home, roster);
        Stock.Forget(CharacterId, ids);
        return true;
    }

    /// <summary>The saddlebag is only loaded while it's open, and it can only change then.</summary>
    private void ReadSaddlebag()
    {
        SaddlebagOpen = Loaded(InventoryType.SaddleBag1) && Loaded(InventoryType.SaddleBag2);
        if (!SaddlebagOpen)
        {
            saddlebag.Unloaded();
            return;
        }
        var items = Items(GameInventoryType.SaddleBag1).Concat(Items(GameInventoryType.SaddleBag2));
        if (Loaded(InventoryType.PremiumSaddleBag1) && Loaded(InventoryType.PremiumSaddleBag2))
            items = items.Concat(Items(GameInventoryType.PremiumSaddleBag1)).Concat(Items(GameInventoryType.PremiumSaddleBag2));
        var totals = Totals(items);
        SaddlebagOpen = saddlebag.Accept(totals);
        if (SaddlebagOpen) Stock.Record(new(CharacterId, StockSnapshot.Saddlebag, 0, "Saddlebag", DateTimeOffset.UtcNow, totals));
    }

    /// <summary>Reads an open retainer's inventory and crystals. <see cref="RetainerVisit"/> decides what to believe.</summary>
    private unsafe void ReadRetainerStock(RetainerManager.Retainer* retainer, DateTimeOffset now)
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null) return;
        foreach (var operation in inventory->PendingOperations)
            if (!operation.IsEmpty) { visit.Moving(); return; }
        if (RetainerPages.Any(p => !Loaded(p.Native)) || !Loaded(InventoryType.RetainerCrystals))
        {
            visit.NotLoaded();
            return;
        }

        var slots = RetainerPages.SelectMany(p => Items(p.Dalamud)).ToList();
        var items = Totals(slots.Concat(Items(GameInventoryType.RetainerCrystals)));
        if (!visit.Read(items, slots.Count, retainer->ItemCount, now)) return;
        Stock.Record(new(CharacterId, StockSnapshot.Retainer, retainer->RetainerId, retainer->NameString, now, items));
    }

    private unsafe void ReadListings(ulong retainerId)
    {
        var inventory = InventoryManager.Instance();
        var container = inventory == null ? null : inventory->GetInventoryContainer(InventoryType.RetainerMarket);
        if (container == null || !container->IsLoaded || container->Size != 20) return;

        var listings = new List<RetainerListing>();
        foreach (var item in Plugin.GameInventory.GetInventoryItems(GameInventoryType.RetainerMarket))
        {
            if (item.IsEmpty || item.Quantity <= 0) continue;
            if (item.InventorySlot >= 20) return;
            var price = inventory->GetRetainerMarketPrice((short)item.InventorySlot);
            // Prices arrive a moment after the items; try again next time.
            if (price == 0 || plugin.Items.Get(item.BaseItemId) is not { } info) return;
            listings.Add(new(info.Id, info.Name, item.IsHq, item.Quantity, price, item.InventorySlot));
        }
        listings.Sort((a, b) => a.Slot.CompareTo(b.Slot));

        // The same listings as the last retainer's means the game hasn't loaded this one's yet.
        if (listings.Count > 0 && lastListings.Retainer != retainerId && listings.SequenceEqual(lastListings.Listings)) return;
        lastListings = (retainerId, listings.ToArray());
        Retainers.UpdateListings(CharacterId, retainerId, lastListings.Listings);
    }

    private static List<(uint Id, bool Hq, long Quantity)> Items(GameInventoryType type)
    {
        var items = new List<(uint, bool, long)>();
        foreach (var item in Plugin.GameInventory.GetInventoryItems(type))
            if (!item.IsEmpty && item.Quantity > 0)
                items.Add((item.BaseItemId, item.IsHq, item.Quantity));
        return items;
    }

    private static StockItem[] Totals(IEnumerable<(uint Id, bool Hq, long Quantity)> items) => items
        .GroupBy(i => (i.Id, i.Hq))
        .Select(g => new StockItem(g.Key.Id, g.Key.Hq, g.Sum(i => i.Quantity)))
        .ToArray();

    private static unsafe bool Loaded(InventoryType type)
    {
        var manager = InventoryManager.Instance();
        var container = manager == null ? null : manager->GetInventoryContainer(type);
        return container != null && container->IsLoaded;
    }
}
