using Bagcheck.Core.Shopping;
using Bagcheck.Core.Stock;
using Xunit;

namespace Bagcheck.Core.Tests;

public class StockTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly StockOptions CountEverything = new(true, true, 72);
    private readonly string path = Path.Combine(Path.GetTempPath(), $"bagcheck-stock-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        File.Delete(path);
        File.Delete(path + ".damaged");
    }

    private static StockSnapshot Saddlebag(params StockItem[] items) => new(1, StockSnapshot.Saddlebag, 0, "Saddlebag", Now, items);

    private static StockSnapshot Retainer(string name, TimeSpan age, params StockItem[] items) =>
        new(1, StockSnapshot.Retainer, (ulong)name.Length, name, Now - age, items);

    [Fact]
    public void AnyQualityCountsHqButHqOnlyDoesNot()
    {
        StockItem[] bags = [new(5057, false, 10), new(5057, true, 3)];

        Assert.Equal(13, StockCount.Of(new(5057, false), bags, [], [], CountEverything, Now).Total);
        Assert.Equal(3, StockCount.Of(new(5057, true), bags, [], [], CountEverything, Now).Total);
    }

    [Fact]
    public void BagsCrystalsSaddlebagAndRetainersAddUp()
    {
        var key = new ItemKey(2, false);
        var holding = StockCount.Of(key, [new(2, false, 100)], [new(2, false, 50)],
            [Saddlebag(new StockItem(2, false, 20)), Retainer("Alpha", TimeSpan.FromHours(1), new StockItem(2, false, 5))],
            CountEverything, Now);

        Assert.Equal(175, holding.Total);
        Assert.Equal(["Bags", "Crystals", "Saddlebag", "Alpha"], holding.Sources.Select(s => s.Label));
    }

    [Fact]
    public void OldRetainerContentsAndSwitchedOffSourcesAreShownButNotCounted()
    {
        var key = new ItemKey(2, false);
        StockSnapshot[] stored = [Saddlebag(new StockItem(2, false, 20)), Retainer("Alpha", TimeSpan.FromHours(100), new StockItem(2, false, 5))];

        var stale = StockCount.Of(key, [], [], stored, CountEverything, Now);
        Assert.Equal(20, stale.Total);
        Assert.NotNull(stale.Sources.Single(s => s.Label == "Alpha").NotCounted);

        var off = StockCount.Of(key, [], [], stored, new(false, false, 1000), Now);
        Assert.Equal(0, off.Total);
        Assert.Equal(3, off.Sources.Count);
    }

    [Fact]
    public void StoreKeepsTheLatestReadingAndSurvivesAReload()
    {
        var store = new StockStore(path, () => Now);
        store.Record(Saddlebag(new StockItem(2, false, 20)));
        store.Record(Saddlebag(new StockItem(2, false, 25)));
        store.Save();

        var snapshot = Assert.Single(new StockStore(path, () => Now).For(1));
        Assert.Equal(25, Assert.Single(snapshot.Items).Quantity);
    }

    [Fact]
    public void ADamagedFileIsKeptAsideAndReported()
    {
        File.WriteAllText(path, """{"Version":1,"Snapshots":[null]}""");
        var store = new StockStore(path, () => Now);

        Assert.Contains("damaged", store.Problem);
        Assert.True(File.Exists(path + ".damaged"));
        store.Record(Saddlebag(new StockItem(2, false, 20)));
        store.Save();
        Assert.Single(new StockStore(path, () => Now).For(1));
    }

    [Fact]
    public void ARetainerThatClosedMidMoveIsShownButNotCounted()
    {
        var store = new StockStore(path, () => Now);
        store.Record(Retainer("Alpha", TimeSpan.Zero, new StockItem(2, false, 5)));
        store.MarkUnsettled(1, (ulong)"Alpha".Length);

        var holding = StockCount.Of(new(2, false), [], [], store.For(1), CountEverything, Now);
        Assert.Equal(0, holding.Total);
        Assert.Equal(5, holding.Sources.Single(s => s.Label == "Alpha").Quantity);
    }

    [Fact]
    public void ContentsSavedByVersion051StillLoadAndCount()
    {
        File.WriteAllText(path, """
            {"Version":1,"Snapshots":[{"CharacterId":1,"Kind":"Retainer","OwnerId":10,"Name":"Alpha","At":"NOW",
            "Items":[{"ItemId":2,"Hq":false,"Quantity":5}]}]}
            """.Replace("NOW", Now.ToString("O")));

        var store = new StockStore(path, () => Now);

        Assert.Null(store.Problem);
        Assert.Equal(5, StockCount.Of(new(2, false), [], [], store.For(1), CountEverything, Now).Total);
    }

    [Fact]
    public void DismissedRetainersAreForgotten()
    {
        var store = new StockStore(path, () => Now);
        store.Record(Retainer("Alpha", TimeSpan.Zero, new StockItem(2, false, 5)));
        store.Record(Retainer("Beta", TimeSpan.Zero, new StockItem(2, false, 5)));
        store.Record(Saddlebag(new StockItem(2, false, 1)));

        store.Forget(1, new HashSet<ulong> { (ulong)"Beta".Length });

        Assert.Equal(["Beta", "Saddlebag"], store.For(1).Select(s => s.Name).Order());
    }
}
