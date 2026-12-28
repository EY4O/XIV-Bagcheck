using Bagcheck.Core.Shopping;
using Xunit;

namespace Bagcheck.Core.Tests;

public class TeamcraftTests
{
    private const string Paste = """
        Gathering :
        3x Iron Ore
        12x Cotton Boll

        Crystals
        40x Fire Shard
        2x Iron Ore
        """;

    [Fact]
    public void ParsesPanelsAndAddsRepeatedItemsTogether()
    {
        var text = TeamcraftText.Parse(Paste);

        Assert.Empty(text.Rejected);
        Assert.Equal(3, text.Lines.Count);
        Assert.Equal(new TeamcraftLine(5, "Iron Ore", "Gathering"), text.Lines[0]);
        Assert.Equal("Crystals", text.Lines[2].Section);
    }

    [Fact]
    public void LinesThatArentItemsAreListed()
    {
        // A plain line followed by an item is a panel heading; one at the end is not.
        var text = TeamcraftText.Parse("Gathering :\r\n0x Nothing\r\nMining\r\n3x Iron Ore\r\nsome note");

        Assert.Equal("Mining", Assert.Single(text.Lines).Section);
        Assert.Equal(2, text.Rejected.Count);
    }

    [Fact]
    public void SeparatorsAndBulletsAreReadAndOddItemLinesAreReported()
    {
        var text = TeamcraftText.Parse("1,000x Iron Ore\n- 3x Cotton Boll\nFire Shard x40\n2x Water Shard\n1.5x Wind Shard\n4X Ice Shard");

        Assert.Equal([1000, 3, 2, 4], text.Lines.Select(l => l.Quantity));
        Assert.Equal("Cotton Boll", text.Lines[1].Name);
        Assert.All(text.Lines, l => Assert.Null(l.Section));     // an odd line isn't taken for a heading
        Assert.Equal(2, text.Rejected.Count);
    }

    private static ItemMatch? Find(string name) => name switch
    {
        "Iron Ore" => new(5111, "Iron Ore", true, false),
        "Iron Ingot" => new(5057, "Iron Ingot", true, true),
        "Allagan Tomestone" => new(28, "Allagan Tomestone", false, false),
        _ => null,
    };

    [Fact]
    public void RowsAreSortedIntoRawCraftableUnmarketableAndUnknown()
    {
        var rows = TeamcraftImport.Resolve(TeamcraftText.Parse("3x Iron Ore\n2x Iron Ingot\n1x Allagan Tomestone\n4x Mystery"), Find);

        Assert.Equal([ImportStatus.Ready, ImportStatus.Craftable, ImportStatus.NotMarketable, ImportStatus.Unknown],
            rows.Select(r => r.Status));
        Assert.True(rows[0].TickedByDefault);
        Assert.False(rows[1].TickedByDefault);
        Assert.True(rows[1].Importable);
        Assert.False(rows[2].Importable);
    }

    [Fact]
    public void ANewImportMakesATeamcraftGroup()
    {
        var list = new ShoppingList();
        var rows = TeamcraftImport.Resolve(TeamcraftText.Parse("3x Iron Ore"), Find);
        var changes = TeamcraftImport.Plan(list, null, rows, rows);
        var outcome = TeamcraftImport.Apply(list, null, " Ingots ", changes, false, DateTimeOffset.UnixEpoch);

        Assert.Equal("Ingots", outcome.Group.Name);
        Assert.Equal(ShoppingGroup.Teamcraft, outcome.Group.Source);
        var item = Assert.Single(list.Items);
        Assert.Equal(3, item.Needed);
        Assert.Equal(outcome.Group.Id, item.GroupId);
    }

    [Fact]
    public void AnUpdateKeepsCraftablesAndHqEntriesTheGroupAlreadyHas()
    {
        var list = new ShoppingList();
        var group = new ShoppingGroup { Name = "Ingots", Source = ShoppingGroup.Teamcraft };
        list.Groups.Add(group);
        list.Add(5111, "Iron Ore", true, 3, group.Id, out _);
        list.Add(5057, "Iron Ingot", false, 2, group.Id, out _);
        var rows = TeamcraftImport.Resolve(TeamcraftText.Parse("6x Iron Ore\n4x Iron Ingot"), Find);

        // The craftable is ticked because the group has it, and the HQ-only entry is updated, not doubled.
        Assert.All(rows, r => Assert.True(TeamcraftImport.TickedFor(list, group.Id, r)));
        Assert.False(TeamcraftImport.TickedFor(list, null, rows[1]));
        Assert.Equal([ChangeKind.Update, ChangeKind.Update], TeamcraftImport.Plan(list, group.Id, rows, rows).Select(c => c.Kind));

        // Unticked by hand, it's still on the pasted list, so it isn't offered for removal.
        Assert.Equal(ChangeKind.Update, Assert.Single(TeamcraftImport.Plan(list, group.Id, rows, rows.Take(1))).Kind);
    }

    [Fact]
    public void UpdatingAGroupChangesAmountsAndOnlyRemovesWhenAsked()
    {
        var list = new ShoppingList();
        var group = new ShoppingGroup { Name = "Ingots", Source = ShoppingGroup.Teamcraft };
        list.Groups.Add(group);
        var original = list.Add(5111, "Iron Ore", false, 3, group.Id, out _);
        list.Add(5057, "Iron Ingot", false, 2, group.Id, out _);

        var rows = TeamcraftImport.Resolve(TeamcraftText.Parse("6x Iron Ore"), Find);
        var changes = TeamcraftImport.Plan(list, group.Id, rows, rows);
        Assert.Equal([ChangeKind.Update, ChangeKind.Remove], changes.Select(c => c.Kind));

        var kept = TeamcraftImport.Apply(list, group.Id, "", changes, false, DateTimeOffset.UnixEpoch);
        Assert.Equal((1, 0), (kept.Updated, kept.Removed));
        Assert.Equal(2, list.Items.Count);

        var ore = list.Items.Single(i => i.ItemId == 5111);
        Assert.Same(original, ore);                          // the same entry, updated in place
        Assert.Equal(6, ore.Needed);

        var removed = TeamcraftImport.Apply(list, group.Id, "", TeamcraftImport.Plan(list, group.Id, rows, rows), true, DateTimeOffset.UnixEpoch);
        Assert.Equal(1, removed.Removed);
        Assert.Single(list.Items);
    }
}
