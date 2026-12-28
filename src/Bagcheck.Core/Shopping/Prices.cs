using System.Collections;
using Bagcheck.Core.Market;

namespace Bagcheck.Core.Shopping;

/// <summary>One market listing picked to fill an amount.</summary>
public sealed record Stack(int WorldId, int Quantity, int UnitPrice);

/// <summary>How much of a fill comes from one world. The cost includes the estimated tax.</summary>
public sealed record WorldShare(int WorldId, long Units, ulong Cost);

/// <summary>The listings picked to cover an amount. Cost includes the estimated tax.</summary>
public sealed record Fill(IReadOnlyList<Stack> Stacks, long Units, ulong Cost)
{
    public static readonly Fill None = new([], 0, 0);

    /// <summary>Average cost of each unit bought, which can be more units than were wanted.</summary>
    public decimal UnitCost => Units == 0 ? 0 : (decimal)Cost / Units;

    /// <summary>What comes from each world, most units first.</summary>
    public IReadOnlyList<WorldShare> ByWorld() => Stacks
        .GroupBy(s => s.WorldId)
        .Select(g => new WorldShare(g.Key, g.Sum(s => (long)s.Quantity), Prices.WithTax(g.Sum(s => (long)s.Quantity * s.UnitPrice))))
        .OrderByDescending(w => w.Units)
        .ToList();
}

/// <summary>An NPC selling the item for gil. NPCs sell NQ, at a fixed price with no tax.</summary>
/// <param name="MorePlaces">How many other NPCs or zones sell it too.</param>
public sealed record NpcOffer(string Npc, string Zone, uint Price, int MorePlaces = 0);

/// <summary>Prices for one shopping list item and the amount still needed.</summary>
/// <param name="Market">The cheapest way to buy <see cref="Wanted"/> across the data centre.</param>
/// <param name="Here">The same on <paramref name="HereWorld"/>, or null if nothing is listed there.</param>
/// <param name="Median">Median price of recent sales, before tax.</param>
public sealed record PriceCheck(
    ItemKey Key,
    long Wanted,
    Fill Market,
    Fill? Here,
    int HereWorld,
    int? Median,
    NpcOffer? Npc,
    MarketSnapshot Source)
{
    // A listing this many times the usual price is flagged rather than quietly added to the total.
    private const long DearTimes = 10;

    private ulong NpcCost => Npc == null ? 0 : Npc.Price * (ulong)Wanted;

    /// <summary>The NPC is the better buy: a smaller bill than the market, or the market can't cover it.</summary>
    public bool NpcIsCheaper => Npc != null && (Market.Units < Wanted || NpcCost < Market.Cost);

    public bool CanFinish => NpcIsCheaper || Market.Units >= Wanted;

    public ulong CostToFinish => NpcIsCheaper ? NpcCost : Market.Cost;

    /// <summary>Covering the amount means buying a listing far above what the item usually sells for.</summary>
    public bool Dear => !NpcIsCheaper && Median is { } median && Market.Stacks.Any(s => s.UnitPrice > median * DearTimes);

    /// <summary>The age that matters: the oldest upload among the worlds you'd buy from.</summary>
    public DateTimeOffset? OldestUpload => Market.Stacks.Count == 0
        ? Source.UploadedAt
        : Market.Stacks.Select(s => Source.WorldUploadedAt(s.WorldId)).Min();
}

public sealed record ShoppingTotal(ulong Cost, int Priced, int CantFinish, int FromNpc, int Dear);

/// <summary>One thing to buy on a stop of the shopping route.</summary>
public sealed record StopItem(ItemKey Key, long Units, ulong Cost);

/// <summary>A world to visit, or the NPC vendors when <see cref="WorldId"/> is null.</summary>
public sealed record ShoppingStop(int? WorldId, IReadOnlyList<StopItem> Items, ulong Cost);

public static class Prices
{
    /// <summary>Market tax is 5% in most places. Universalis prices don't include it, so totals here are estimates.</summary>
    public const decimal EstimatedTax = 0.05m;

    // Up to this many units the picks are worked out exactly; beyond it the cheapest stacks are taken first.
    private const long ExactUnits = 2_000;

    public static ulong WithTax(long gil) => (ulong)decimal.Round(gil * (1 + EstimatedTax));

    public static bool Counts(MarketListing listing, bool hqOnly) =>
        listing is { PricePerUnit: > 0, Quantity: > 0 } && (listing.Hq || !hqOnly);

    /// <summary>
    /// The listings that cover the amount for the least gil. Listings only sell whole, so for a few units a small dear
    /// stack can beat a big cheap one. If there isn't enough listed, everything there is.
    /// </summary>
    /// <param name="world">Only listings from this world, or null for all of them.</param>
    public static Fill Cheapest(IEnumerable<MarketListing> listings, long wanted, bool hqOnly, int? world = null)
    {
        if (wanted <= 0) return Fill.None;
        var offers = listings
            .Where(l => Counts(l, hqOnly) && (world == null || l.WorldID == world))
            .OrderBy(l => l.PricePerUnit)
            .ThenBy(l => l.Quantity)
            .Select(l => new Stack(l.WorldID ?? 0, l.Quantity, l.PricePerUnit))
            .ToList();
        if (offers.Count == 0) return Fill.None;
        if (offers.Sum(o => (long)o.Quantity) <= wanted) return ToFill(offers);

        var picked = new List<Stack>();
        var left = wanted;
        var next = 0;
        while (left > ExactUnits && offers[next].Quantity <= left)
        {
            picked.Add(offers[next]);
            left -= offers[next++].Quantity;
        }
        if (left > 0) picked.AddRange(Cover(offers.GetRange(next, offers.Count - next), (int)left));
        return ToFill(picked);
    }

    /// <summary>
    /// The cheapest set of whole stacks holding at least <paramref name="wanted"/> units, which must be available.
    /// Works up the least it costs to have each number of units, one stack at a time.
    /// </summary>
    private static List<Stack> Cover(List<Stack> offers, int wanted)
    {
        var cost = new long[wanted + 1];
        Array.Fill(cost, long.MaxValue, 1, wanted);
        var used = new BitArray[offers.Count];
        for (var i = 0; i < offers.Count; i++)
        {
            used[i] = new BitArray(wanted + 1);
            var price = (long)offers[i].Quantity * offers[i].UnitPrice;
            for (var units = wanted; units > 0; units--)
            {
                var before = cost[Math.Max(0, units - offers[i].Quantity)];
                if (before == long.MaxValue || before + price >= cost[units]) continue;
                cost[units] = before + price;
                used[i][units] = true;
            }
        }

        var picked = new List<Stack>();
        for (int i = offers.Count - 1, units = wanted; i >= 0 && units > 0; i--)
        {
            if (!used[i][units]) continue;
            picked.Add(offers[i]);
            units = Math.Max(0, units - offers[i].Quantity);
        }
        picked.Reverse();
        return picked;
    }

    private static Fill ToFill(IReadOnlyList<Stack> stacks) => new(stacks, stacks.Sum(s => (long)s.Quantity),
        WithTax(stacks.Sum(s => (long)s.Quantity * s.UnitPrice)));

    public static int? Median(IEnumerable<MarketSale> sales, bool hqOnly, int sample = 20)
    {
        var prices = sales.Where(s => s is { PricePerUnit: > 0, Quantity: > 0 } && (s.Hq || !hqOnly))
            .OrderByDescending(s => s.Timestamp)
            .Take(sample)
            .Select(s => s.PricePerUnit)
            .Order()
            .ToArray();
        if (prices.Length == 0) return null;
        var middle = prices.Length / 2;
        return prices.Length % 2 == 1 ? prices[middle] : (int)Math.Round((prices[middle - 1] + (long)prices[middle]) / 2.0);
    }

    /// <param name="currentWorld">The world you're on, for the "here" price.</param>
    /// <param name="npc">An NPC selling the item; ignored for HQ-only items, as NPCs sell NQ.</param>
    public static PriceCheck Check(ItemKey key, long wanted, MarketSnapshot market, int currentWorld, NpcOffer? npc)
    {
        var listings = market.Data.Listings ?? [];
        var here = Cheapest(listings, wanted, key.HqOnly, currentWorld);
        return new(
            key,
            wanted,
            Cheapest(listings, wanted, key.HqOnly),
            here.Units > 0 ? here : null,
            currentWorld,
            Median(market.Data.RecentHistory ?? [], key.HqOnly),
            key.HqOnly ? null : npc,
            market);
    }

    public static ShoppingTotal Total(IEnumerable<PriceCheck> checks)
    {
        ulong cost = 0;
        int priced = 0, cantFinish = 0, fromNpc = 0, dear = 0;
        foreach (var check in checks.Where(c => c.Wanted > 0))
        {
            priced++;
            if (!check.CanFinish) cantFinish++;
            if (check.NpcIsCheaper) fromNpc++;
            if (check.Dear) dear++;
            cost += check.CostToFinish;
        }
        return new(cost, priced, cantFinish, fromNpc, dear);
    }

    /// <summary>The same purchases sorted by where to make them: the world with most to buy first, NPC vendors last.</summary>
    public static IReadOnlyList<ShoppingStop> Route(IEnumerable<PriceCheck> checks)
    {
        var worlds = new Dictionary<int, List<StopItem>>();
        var npcs = new List<StopItem>();
        foreach (var check in checks.Where(c => c.Wanted > 0))
        {
            if (check.NpcIsCheaper)
            {
                npcs.Add(new(check.Key, check.Wanted, check.CostToFinish));
                continue;
            }
            foreach (var share in check.Market.ByWorld())
            {
                if (!worlds.TryGetValue(share.WorldId, out var items)) worlds[share.WorldId] = items = [];
                items.Add(new(check.Key, share.Units, share.Cost));
            }
        }
        var stops = worlds.Select(w => Stop(w.Key, w.Value)).OrderByDescending(s => s.Items.Count).ThenByDescending(s => s.Cost).ToList();
        if (npcs.Count > 0) stops.Add(Stop(null, npcs));
        return stops;
    }

    private static ShoppingStop Stop(int? world, List<StopItem> items) =>
        new(world, items, items.Aggregate(0ul, (sum, item) => sum + item.Cost));
}
