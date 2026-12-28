using Bagcheck.Core.Market;
using Bagcheck.Core.Retainers;
using Xunit;

namespace Bagcheck.Core.Tests;

public class RetainerTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
    private readonly string path = Path.Combine(Path.GetTempPath(), $"bagcheck-retainers-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        File.Delete(path);
        File.Delete(path + ".damaged");
    }

    private const uint Home = 63;

    private RetainerStore Store() => new(path, () => Now);

    private static RetainerListing Listing(uint item, string name, ulong price, bool hq = false, int quantity = 1) =>
        new(item, name, hq, quantity, price, 0);

    [Fact]
    public void RosterAddsUpdatesAndDropsDismissedRetainers()
    {
        var store = Store();
        store.UpdateRoster(1, Home, [(10, "Alpha", true, 500, 3), (11, "Beta", false, 0, 0)]);
        store.UpdateRoster(1, Home, [(10, "Alpha", true, 750, 4)]);

        var retainer = Assert.Single(store.For(1));
        Assert.Equal(750u, retainer.Gil);
        Assert.Equal(4, retainer.MarketCount);
        Assert.True(store.Dirty);
    }

    [Fact]
    public void RetainersAreKeptPerCharacter()
    {
        var store = Store();
        store.UpdateRoster(1, Home, [(10, "Alpha", true, 0, 0)]);
        store.UpdateRoster(2, Home, [(20, "Gamma", true, 0, 0)]);

        Assert.Equal("Alpha", Assert.Single(store.For(1)).Name);
        Assert.Equal("Gamma", Assert.Single(store.For(2)).Name);
    }

    [Fact]
    public void ListingsSurviveASaveAndReload()
    {
        var store = Store();
        store.UpdateRoster(1, Home, [(10, "Alpha", true, 0, 1)]);
        store.UpdateListings(1, 10, [Listing(5057, "Iron Ore", 12, quantity: 99)]);
        store.Save();

        var loaded = Assert.Single(new RetainerStore(path, () => Now).For(1));
        var listing = Assert.Single(loaded.Listings!);
        Assert.Equal("Iron Ore", listing.Name);
        Assert.Equal(99, listing.Quantity);
        Assert.Equal(Now, loaded.ListingsSeenAt);
    }

    [Fact]
    public void ADamagedFileIsKeptAsideAndSavingGoesOn()
    {
        File.WriteAllText(path, "{ not json");
        var store = Store();
        store.UpdateRoster(1, Home, [(10, "Alpha", true, 0, 0)]);
        store.Save();

        Assert.NotNull(store.Problem);
        Assert.Equal("{ not json", File.ReadAllText(path + ".damaged"));
        Assert.Single(new RetainerStore(path, () => Now).For(1));
    }

    [Fact]
    public void ALowerCountAtTheBellMeansSomethingSold()
    {
        var store = Store();
        store.UpdateRoster(1, Home, [(10, "Alpha", true, 0, 1)]);    // the game's count lags behind two new listings
        store.UpdateListings(1, 10, [Listing(1, "A", 5), Listing(2, "B", 5)]);
        Assert.False(store.For(1)[0].ListingsChanged);

        store.UpdateRoster(1, Home, [(10, "Alpha", true, 0, 2)]);    // it catches up
        Assert.False(store.For(1)[0].ListingsChanged);
        Assert.Equal(2, store.For(1)[0].Listed);

        store.UpdateListings(1, 10, [Listing(1, "A", 5), Listing(2, "B", 5)]);
        store.UpdateRoster(1, Home, [(10, "Alpha", true, 900, 1)]);  // one sold
        Assert.True(store.For(1)[0].ListingsChanged);
        Assert.Equal(1, store.For(1)[0].Listed);
    }

    [Fact]
    public void OtherCharactersOnTheSameWorldAreYoursToo()
    {
        var store = Store();
        store.UpdateRoster(1, Home, [(10, "Alpha", true, 0, 0)]);
        store.UpdateRoster(2, Home, [(20, "Beta", true, 0, 0)]);
        store.UpdateRoster(3, Home + 1, [(30, "Gamma", true, 0, 0)]);

        Assert.Equal(["Alpha", "Beta"], store.OwnNames(1, Home).Order());
    }

    [Fact]
    public void WhenListingsWereSeenIsSavedEvenIfNothingChanged()
    {
        var time = Now;
        var store = new RetainerStore(path, () => time);
        store.UpdateRoster(1, Home, [(10, "Alpha", true, 0, 0)]);
        store.UpdateListings(1, 10, []);
        store.Save();

        store.UpdateListings(1, 10, []);
        Assert.False(store.Dirty);
        time += TimeSpan.FromMinutes(11);
        store.UpdateListings(1, 10, []);
        Assert.True(store.Dirty);
    }

    [Fact]
    public void TotalsCountActiveRetainersOnly()
    {
        RetainerRecord[] records =
        [
            new(1, 10, "Alpha", 0, true, 1_000, 3, Now, [Listing(1, "A", 5), Listing(2, "B", 5), Listing(3, "C", 5)]),
            new(1, 11, "Beta", 1, false, 50, 4, Now),
        ];
        var totals = RetainerView.Totals(records);

        Assert.Equal(1, totals.Active);
        Assert.Equal(2, totals.Total);
        Assert.Equal(3, totals.Listed);
        Assert.Equal(20, totals.Slots);
        Assert.Equal(1_050ul, totals.Gil);
    }

    [Fact]
    public void FilterMatchesRetainerNamesAndListedItems()
    {
        RetainerRecord[] records =
        [
            new(1, 10, "Alpha", 0, true, 0, 1, Now, [Listing(5057, "Iron Ore", 12)]),
            new(1, 11, "Beta", 1, true, 0, 0, Now, []),
        ];

        Assert.Equal(2, RetainerView.Filter(records, "", true).Count);
        var byItem = Assert.Single(RetainerView.Filter(records, "iron", true));
        Assert.True(byItem.ListingMatched);
        var byName = Assert.Single(RetainerView.Filter(records, "bet", true));
        Assert.False(byName.ListingMatched);
    }

    [Fact]
    public void ListsSavedByVersion051StillLoad()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                {"Version":1,"Retainers":[{"CharacterId":1,"RetainerId":10,"Name":"Alpha","Order":0,"Available":true,"Gil":5,
                "MarketCount":1,"SeenAt":"NOW","Listings":[{"ItemId":5057,"Name":"Iron Ore","Hq":false,"Quantity":3,"UnitPrice":12,"Slot":0}],
                "ListingsSeenAt":"NOW"}]}
                """.Replace("NOW", Now.ToString("O")));

            var store = new RetainerStore(file, () => Now);

            Assert.Null(store.Problem);
            var record = Assert.Single(store.For(1));
            Assert.False(record.ListingsChanged);
            Assert.Equal(1, record.Listed);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static MarketSnapshot Market(params MarketListing[] listings) =>
        new("Gilgamesh", Now, new MarketData { ItemID = 5057, LastUploadTime = 1, Listings = listings });

    [Fact]
    public void CompareIgnoresYourOwnRetainersAndTheOtherQuality()
    {
        var own = new HashSet<string>(["Alpha"], StringComparer.OrdinalIgnoreCase);
        var listing = Listing(5057, "Iron Ore", 12);
        var market = Market(new(8, 5, false, RetainerName: "alpha"), new(9, 5, true, RetainerName: "Zed"), new(10, 5, false, RetainerName: "Zed"));

        var comparison = RetainerView.Compare(listing, market, own);

        Assert.Equal(Standing.Undercut, comparison.Standing);
        Assert.Equal(2ul, comparison.By);
        Assert.Equal(10, comparison.Cheapest);
    }

    [Fact]
    public void CompareSaysLowestOrNotChecked()
    {
        var listing = Listing(5057, "Iron Ore", 12);
        Assert.Equal(Standing.Lowest, RetainerView.Compare(listing, Market(new MarketListing(12, 5, false)), new HashSet<string>()).Standing);
        Assert.Equal(Standing.Lowest, RetainerView.Compare(listing, Market(), new HashSet<string>()).Standing);
        Assert.Equal(Standing.NoData, RetainerView.Compare(listing,
            new MarketSnapshot("Gilgamesh", Now, new MarketData { ItemID = 5057, LastUploadTime = 0 }), new HashSet<string>()).Standing);
        Assert.Equal(Standing.Unknown, RetainerView.Compare(listing, null, new HashSet<string>()).Standing);
    }
}
