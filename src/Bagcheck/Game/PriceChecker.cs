using System;
using System.Collections.Generic;
using System.Linq;
using Bagcheck.Core.Market;
using Bagcheck.Core.Shopping;

namespace Bagcheck.Game;

/// <summary>
/// Data-centre prices for what the shopping list still needs. Universalis is only asked when you press the button; what
/// it sent is kept, so prices follow the list as amounts change or you travel.
/// </summary>
public sealed class PriceChecker(Plugin plugin) : IDisposable
{
    private readonly record struct Asked(long Wanted, int World, NpcOffer? Npc, MarketSnapshot Market);

    private readonly Dictionary<ItemKey, (Asked Asked, PriceCheck Check)> worked = [];
    private readonly Dictionary<uint, NpcOffer?> npcs = [];

    /// <summary>The fetch itself: progress, failures and when it was done.</summary>
    public MarketCheck Fetch { get; } = new(plugin.Market.Client, 20);

    public string DataCentre => Fetch.Scope;

    /// <summary>You've travelled to a data centre these prices don't cover.</summary>
    public bool Elsewhere => DataCentre.Length > 0 && Worlds.DataCentre is { Length: > 0 } here && here != DataCentre;

    public void Start(IEnumerable<Need> needs) => Fetch.Start(needs.Where(n => !n.Done).Select(n => Request(n.Key)), Worlds.DataCentre);

    /// <summary>Prices for what's needed now, or null if the item wasn't in the last check.</summary>
    public PriceCheck? For(Need need)
    {
        if (need.Done || Fetch.For(DataCentre, Request(need.Key)) is not { } market) return null;
        var asked = new Asked(need.Short, (int)Worlds.Current, Npc(need.Key.ItemId), market);
        if (!worked.TryGetValue(need.Key, out var last) || last.Asked != asked)
            worked[need.Key] = last = (asked, Prices.Check(need.Key, asked.Wanted, market, asked.World, asked.Npc));
        return last.Check;
    }

    /// <summary>Why an item has no price after a check.</summary>
    public string WhyNot(ItemKey key) => Fetch.FailureOf(Request(key)) ?? "Added since the last check.";

    private static MarketRequest Request(ItemKey key) => new(key.ItemId, key.HqOnly ? true : null);

    private NpcOffer? Npc(uint itemId)
    {
        if (npcs.TryGetValue(itemId, out var known)) return known;
        var index = plugin.Vendors.Index;
        if (index.ItemCount == 0) return null; // still being read
        var offers = index.For(itemId);
        return npcs[itemId] = offers.Count == 0 ? null
            : new NpcOffer(offers[0].Npc, offers[0].Place.Zone, offers[0].Price, offers.Count - 1);
    }

    public void Dispose() => Fetch.Dispose();
}
