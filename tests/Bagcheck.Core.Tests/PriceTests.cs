using Bagcheck.Core.Market;
using Bagcheck.Core.Shopping;
using Xunit;

namespace Bagcheck.Core.Tests;

public class PriceTests
{
    private const int Here = 73, Jenova = 40, Siren = 57;

    private static MarketListing L(int price, int quantity, int world, bool hq = false) => new(price, quantity, hq, world);

    private static MarketSnapshot Market(MarketListing[] listings, MarketSale[]? sales = null) =>
        new("Aether", DateTimeOffset.UnixEpoch, new MarketData { ItemID = 1, LastUploadTime = 1, Listings = listings, RecentHistory = sales });

    [Fact]
    public void FillTakesWholeStacksAndAddsTax()
    {
        var fill = Prices.Cheapest([L(100, 10, Here), L(80, 5, Jenova), L(90, 10, Siren)], 12, false);

        Assert.Equal([80, 90], fill.Stacks.Select(s => s.UnitPrice));
        Assert.Equal(15, fill.Units);                     // whole stacks: 15 for 12 wanted
        Assert.Equal(1_365ul, fill.Cost);                 // (400 + 900) * 1.05
        Assert.Equal([new WorldShare(Siren, 10, 945), new WorldShare(Jenova, 5, 420)], fill.ByWorld());
    }

    [Fact]
    public void AFewUnitsDontBuyABigStackJustBecauseEachIsCheaper()
    {
        var one = Prices.Cheapest([L(10, 99, Jenova), L(12, 1, Siren)], 1, false);
        Assert.Equal((1L, 13ul), (one.Units, one.Cost));

        // Two singles beat finishing off with the big stack.
        var three = Prices.Cheapest([L(10, 1, Here), L(11, 99, Jenova), L(12, 1, Siren), L(12, 1, Siren)], 3, false);
        Assert.Equal([10, 12, 12], three.Stacks.Select(s => s.UnitPrice));

        // But the big stack wins once it's the smaller bill.
        Assert.Equal(99, Prices.Cheapest([L(10, 99, Jenova), L(100, 50, Siren)], 50, false).Units);
    }

    [Fact]
    public void FillIsNeverDearerThanAnyOtherChoice()
    {
        var random = new Random(1);
        for (var round = 0; round < 300; round++)
        {
            var listings = Enumerable.Range(0, 9).Select(_ => L(random.Next(1, 30), random.Next(1, 20), Here)).ToArray();
            var wanted = random.Next(1, listings.Sum(l => l.Quantity) + 1);
            var best = Enumerable.Range(1, (1 << listings.Length) - 1)
                .Select(set => listings.Where((_, i) => (set & (1 << i)) != 0).ToList())
                .Where(set => set.Sum(l => l.Quantity) >= wanted)
                .Min(set => set.Sum(l => (long)l.Quantity * l.PricePerUnit));

            var fill = Prices.Cheapest(listings, wanted, false);
            Assert.True(fill.Units >= wanted);
            Assert.Equal(best, fill.Stacks.Sum(s => (long)s.Quantity * s.UnitPrice));
        }
    }

    [Fact]
    public void LargeAmountsAreStillCovered()
    {
        var listings = Enumerable.Range(0, 1_200).Select(i => L(100 + i, 99, i % 2 == 0 ? Here : Jenova)).ToArray();
        var fill = Prices.Cheapest(listings, 99_999, false);

        Assert.InRange(fill.Units, 99_999, 99_999 + 98);
        Assert.Equal(1_011, fill.Stacks.Count);

        // A stack bigger than what's left, as crystals have, must not be passed over.
        Assert.Equal(9_999, Prices.Cheapest([L(37, 9_999, Here), .. Enumerable.Repeat(L(500, 99, Jenova), 50)], 2_664, false).Units);
    }

    [Fact]
    public void FillRespectsQualityAndWorld()
    {
        MarketListing[] listings = [L(50, 5, Jenova, hq: true), L(100, 5, Here)];

        Assert.Equal(50, Prices.Cheapest(listings, 5, false).Stacks[0].UnitPrice);   // HQ counts for any quality
        Assert.Equal(50, Prices.Cheapest(listings, 5, true).Stacks[0].UnitPrice);
        Assert.Equal(5, Prices.Cheapest(listings, 10, true).Units);                  // only the HQ stack
        Assert.Equal(100, Prices.Cheapest(listings, 5, false, Here).Stacks[0].UnitPrice);
        Assert.Same(Fill.None, Prices.Cheapest(listings, 0, false));
    }

    [Fact]
    public void TrollListingsDoNotOverflow()
    {
        var fill = Prices.Cheapest([L(999_999_999, 9_999, Jenova), L(999_999_999, 9_999, Siren)], 20_000, false);
        Assert.True(fill.Cost > 20_000_000_000_000ul);
    }

    [Fact]
    public void MedianUsesTheLatestSalesOfTheRightQuality()
    {
        MarketSale[] sales = [new(10, 1, false, 1), new(30, 1, false, 2), new(20, 1, false, 3), new(1_000, 1, true, 4)];

        Assert.Equal(25, Prices.Median(sales, false));     // 10, 20, 30, 1000 -> (20 + 30) / 2
        Assert.Equal(1_000, Prices.Median(sales, true));
        Assert.Equal(510, Prices.Median(sales, false, sample: 2)); // the two newest, 20 and the HQ 1,000
        Assert.Null(Prices.Median([], false));
    }

    [Fact]
    public void CheckReportsHereAndMedian()
    {
        var market = Market([L(120, 10, Here), L(80, 5, Jenova), L(90, 10, Siren)], [new(95, 1, false, 1)]);
        var check = Prices.Check(new ItemKey(1, false), 12, market, Here, null);

        Assert.Equal(15, check.Market.Units);
        Assert.Equal(10, check.Here!.Units);
        Assert.Equal(95, check.Median);
        Assert.True(check.CanFinish);
    }

    [Fact]
    public void AnNpcIsComparedOnTheWholeBill()
    {
        // 10 gil each beats the NPC's 12, but only if you want 99 of them.
        var check = Prices.Check(new ItemKey(1, false), 1, Market([L(10, 99, Jenova)]), Here, new NpcOffer("Vral", "The Crystarium", 12));

        Assert.True(check.NpcIsCheaper);
        Assert.Equal(12ul, check.CostToFinish);
    }

    [Fact]
    public void TheAgeShownIsTheOldestWorldBoughtFrom()
    {
        var source = new MarketSnapshot("Aether", DateTimeOffset.UnixEpoch, new MarketData
        {
            ItemID = 1, LastUploadTime = 9_000, Listings = [L(10, 5, Jenova), L(11, 5, Siren), L(500, 5, Here)],
            WorldUploadTimes = new() { [Jenova] = 9_000, [Siren] = 4_000, [Here] = 1_000 },
        });

        Assert.Equal(9_000, Prices.Check(new ItemKey(1, false), 5, source, Here, null).OldestUpload!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(4_000, Prices.Check(new ItemKey(1, false), 10, source, Here, null).OldestUpload!.Value.ToUnixTimeMilliseconds());
        Assert.Null(source.WorldUploadedAt(99));
    }

    [Fact]
    public void AListingFarAboveTheUsualPriceIsFlagged()
    {
        MarketSale[] sales = [new(100, 1, false, 1)];
        Assert.False(Prices.Check(new ItemKey(1, false), 1, Market([L(900, 1, Here)], sales), Here, null).Dear);
        Assert.True(Prices.Check(new ItemKey(1, false), 1, Market([L(999_999_999, 1, Here)], sales), Here, null).Dear);
    }

    [Fact]
    public void TheRouteSortsPurchasesByWorldWithNpcsLast()
    {
        var npc = new NpcOffer("Vral", "The Crystarium", 1);
        PriceCheck[] checks =
        [
            Prices.Check(new ItemKey(1, false), 15, Market([L(10, 10, Jenova), L(20, 5, Siren)]), Here, null),
            Prices.Check(new ItemKey(2, false), 5, Market([L(10, 5, Siren)]), Here, null),
            Prices.Check(new ItemKey(3, false), 5, Market([L(10, 5, Siren)]), Here, npc),
        ];
        var route = Prices.Route(checks);

        Assert.Equal([Siren, Jenova, null], route.Select(s => s.WorldId));
        Assert.Equal([1u, 2u], route[0].Items.Select(i => i.Key.ItemId));
        Assert.Equal(5ul, route[2].Cost);
        Assert.Equal(Prices.Total(checks).Cost, route.Aggregate(0ul, (sum, s) => sum + s.Cost));
    }

    [Fact]
    public void AnNpcWinsWhenCheaperOrWhenTheMarketRunsShort()
    {
        var npc = new NpcOffer("Vral", "The Crystarium", 100);
        var cheapMarket = Prices.Check(new ItemKey(1, false), 10, Market([L(50, 10, Jenova)]), Here, npc);
        var dearMarket = Prices.Check(new ItemKey(1, false), 10, Market([L(150, 10, Jenova)]), Here, npc);
        var shortMarket = Prices.Check(new ItemKey(1, false), 10, Market([L(50, 2, Jenova)]), Here, npc);
        var hqOnly = Prices.Check(new ItemKey(1, true), 10, Market([L(150, 10, Jenova, hq: true)]), Here, npc);

        Assert.False(cheapMarket.NpcIsCheaper);
        Assert.True(dearMarket.NpcIsCheaper);
        Assert.Equal(1_000ul, dearMarket.CostToFinish);
        Assert.True(shortMarket.NpcIsCheaper);
        Assert.Null(hqOnly.Npc);                           // NPCs only sell NQ
    }

    [Fact]
    public void TotalAddsTheCheaperWayForEachItem()
    {
        var npc = new NpcOffer("Vral", "The Crystarium", 100);
        PriceCheck[] checks =
        [
            Prices.Check(new ItemKey(1, false), 10, Market([L(150, 10, Jenova)]), Here, npc),  // NPC: 1,000
            Prices.Check(new ItemKey(2, false), 10, Market([L(10, 10, Jenova)]), Here, null),  // market: 105
            Prices.Check(new ItemKey(3, false), 10, Market([L(10, 4, Jenova)]), Here, null),   // short: 42
        ];

        var total = Prices.Total(checks);

        Assert.Equal(1_147ul, total.Cost);
        Assert.Equal(3, total.Priced);
        Assert.Equal(1, total.CantFinish);
        Assert.Equal(1, total.FromNpc);
    }
}
