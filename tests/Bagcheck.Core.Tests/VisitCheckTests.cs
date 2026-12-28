using Bagcheck.Core.Stock;
using Xunit;

namespace Bagcheck.Core.Tests;

public class VisitCheckTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly StockItem[] Ore = [new(5111, false, 99)];
    private static readonly StockItem[] Less = [new(5111, false, 9)];

    private static DateTimeOffset At(double seconds) => Start.AddSeconds(seconds);

    private static RetainerVisit Opened()
    {
        var visit = new RetainerVisit();
        Assert.False(visit.Open(10, At(0)));
        Assert.True(visit.Open(10, At(1)));
        Assert.False(visit.Read(Ore, 1, 1, At(1)));
        Assert.True(visit.Read(Ore, 1, 1, At(2)));
        return visit;
    }

    [Fact]
    public void TheFirstReadingHasToMatchTheGamesCountAndHoldStill()
    {
        var visit = new RetainerVisit();
        visit.Open(10, At(0));

        Assert.False(visit.Read(Ore, 1, 4, At(1)));     // the last retainer's pages
        Assert.False(visit.Read(Ore, 1, 1, At(1.25)));
        Assert.False(visit.Read(Less, 1, 1, At(2)));    // still changing
        Assert.False(visit.Read(Less, 1, 1, At(2.75)));
        Assert.True(visit.Read(Less, 1, 1, At(3)));
    }

    [Fact]
    public void AfterThatChangesCountAtOnceEvenIfTheGamesCountLags()
    {
        var visit = Opened();
        Assert.True(visit.Read(Less, 1, 1, At(2.25)));
        Assert.True(visit.Read([], 0, 1, At(2.5)));     // took the last stack
    }

    [Fact]
    public void PagesEmptiedByTheGameAreNotBelieved()
    {
        var visit = new RetainerVisit();
        var many = Enumerable.Range(1, 30).Select(i => new StockItem((uint)i, false, 1)).ToArray();
        visit.Open(10, At(0));
        visit.Read(many, 30, 30, At(1));
        Assert.True(visit.Read(many, 30, 30, At(2)));

        Assert.False(visit.Read([], 0, 30, At(2.25)));
    }

    [Fact]
    public void ClosingMidMoveIsRememberedButUnloadingPagesIsNot()
    {
        var visit = Opened();
        visit.NotLoaded();
        Assert.False(visit.Unsettled);
        visit.Moving();
        Assert.True(visit.Unsettled);
        Assert.True(visit.Read(Less, 1, 1, At(3)));
        Assert.False(visit.Unsettled);
    }

    [Fact]
    public void AnotherRetainerStartsOver()
    {
        var visit = Opened();
        Assert.False(visit.Open(11, At(3)));
        Assert.False(visit.Read(Ore, 1, 1, At(4)));
    }

    [Fact]
    public void ARosterLeftOverFromAnotherCharacterIsRefused()
    {
        var guard = new RosterGuard();
        Assert.True(guard.Accept(1, [10, 11]));
        Assert.False(guard.Accept(2, [10, 11]));
        Assert.True(guard.Accept(2, [20]));
        Assert.True(guard.Accept(1, [10, 12]));
    }

    [Fact]
    public void ASaddlebagLeftOverFromAnotherCharacterIsRefused()
    {
        var guard = new SaddlebagGuard();
        Assert.True(guard.Accept(Ore));
        guard.CharacterChanged();       // logged out
        guard.CharacterChanged();       // logged in as someone else
        Assert.False(guard.Accept(Ore));
        Assert.False(guard.Accept([]));
        Assert.True(guard.Accept(Less));
        Assert.True(guard.Accept(Ore));

        guard.CharacterChanged();
        guard.Unloaded();
        Assert.True(guard.Accept(Ore)); // freshly loaded, so it really is the same
    }
}
