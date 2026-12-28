using System.Text.Json.Serialization;

namespace Bagcheck.Core.Retainers;

public sealed record RetainerListing(uint ItemId, string Name, bool Hq, int Quantity, ulong UnitPrice, uint Slot);

/// <summary>One retainer as last seen. <see cref="Listings"/> is null until its market has been opened once.</summary>
/// <param name="MarketCount">The game's own count of listings, refreshed at every summoning bell.</param>
/// <param name="CountWhenListed">What <paramref name="MarketCount"/> was when the listings were read.</param>
/// <param name="HomeWorld">The character's home world, or 0 if it was saved before this was kept.</param>
public sealed record RetainerRecord(
    ulong CharacterId,
    ulong RetainerId,
    string Name,
    int Order,
    bool Available,
    uint Gil,
    int MarketCount,
    DateTimeOffset SeenAt,
    RetainerListing[]? Listings = null,
    DateTimeOffset? ListingsSeenAt = null,
    int? CountWhenListed = null,
    uint HomeWorld = 0)
{
    /// <summary>
    /// The bell shows a different number of listings from the ones read, so some have sold or changed since. The game's
    /// count can lag just after listing something, so it only means anything once it has moved.
    /// </summary>
    [JsonIgnore]
    public bool ListingsChanged => Listings != null && MarketCount != Listings.Length &&
                                   (CountWhenListed is not { } then ? MarketCount < Listings.Length : MarketCount != then);

    /// <summary>The best count there is of what's on the market.</summary>
    [JsonIgnore]
    public int Listed => Listings == null || ListingsChanged ? MarketCount : Listings.Length;
}

/// <summary>Every character's retainers as last seen, kept in retainers.json.</summary>
public sealed class RetainerStore
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(60);

    // Readings repeat while a bell is open; if nothing changed, "last seen" only needs saving now and then.
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(10);

    private readonly JsonFile<Document> file;
    private readonly Func<DateTimeOffset> clock;
    private readonly List<RetainerRecord> records = [];
    private DateTimeOffset savedAt;

    private sealed record Document(int Version, List<RetainerRecord> Retainers);

    public string? Problem => file.Problem;
    public bool Dirty { get; private set; }

    public RetainerStore(string path, Func<DateTimeOffset>? clock = null)
    {
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        file = new(path, "retainers");
        var document = file.Load(d => d is { Version: 1, Retainers: not null } && d.Retainers.All(r =>
            r is not null && r.CharacterId != 0 && r.RetainerId != 0 && !string.IsNullOrWhiteSpace(r.Name) &&
            r.Listings?.Any(l => l?.Name is null) != true));
        if (document == null) return;
        var cutoff = this.clock() - KeepFor;
        records.AddRange(document.Retainers.Where(r => r.SeenAt >= cutoff));
    }

    public IReadOnlyList<RetainerRecord> For(ulong characterId) =>
        records.Where(r => r.CharacterId == characterId).OrderBy(r => r.Order).ToList();

    /// <summary>
    /// Names of the retainers that sell for you on a world: this character's, and those of your other characters that
    /// live there.
    /// </summary>
    public IReadOnlySet<string> OwnNames(ulong characterId, uint homeWorld) => records
        .Where(r => r.CharacterId == characterId || (homeWorld != 0 && r.HomeWorld == homeWorld))
        .Select(r => r.Name)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names, order, gil and market counts from the game's retainer list. Dismissed retainers are dropped.</summary>
    public void UpdateRoster(ulong characterId, uint homeWorld,
        IReadOnlyList<(ulong Id, string Name, bool Available, uint Gil, int MarketCount)> roster)
    {
        if (characterId == 0 || roster.Count == 0) return;
        var now = clock();
        for (var order = 0; order < roster.Count; order++)
        {
            var (id, name, available, gil, count) = roster[order];
            var index = records.FindIndex(r => r.CharacterId == characterId && r.RetainerId == id);
            if (index < 0)
            {
                records.Add(new(characterId, id, name, order, available, gil, count, now, HomeWorld: homeWorld));
                Dirty = true;
                continue;
            }
            var old = records[index];
            records[index] = old with
            {
                Name = name, Order = order, Available = available, Gil = gil, MarketCount = count, HomeWorld = homeWorld, SeenAt = now,
            };
            if (records[index] with { SeenAt = old.SeenAt } != old) Dirty = true;
        }
        var ids = roster.Select(r => r.Id).ToHashSet();
        if (records.RemoveAll(r => r.CharacterId == characterId && !ids.Contains(r.RetainerId)) > 0) Dirty = true;
        if (now - savedAt >= RefreshEvery) Dirty = true;
    }

    /// <summary>The listings of a retainer whose market was just read.</summary>
    public void UpdateListings(ulong characterId, ulong retainerId, RetainerListing[] listings)
    {
        var index = records.FindIndex(r => r.CharacterId == characterId && r.RetainerId == retainerId);
        if (index < 0) return;
        var now = clock();
        var old = records[index];
        var same = old.Listings != null && old.Listings.SequenceEqual(listings);
        if (!same || old.CountWhenListed != old.MarketCount || now - savedAt >= RefreshEvery) Dirty = true;
        records[index] = old with { Listings = same ? old.Listings : listings, ListingsSeenAt = now, CountWhenListed = old.MarketCount };
    }

    public void Save()
    {
        if (!file.Save(new Document(1, records))) return;
        savedAt = clock();
        Dirty = false;
    }
}
