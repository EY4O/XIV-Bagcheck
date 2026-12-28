namespace Bagcheck.Core.Stock;

/// <summary>
/// Decides when what the game has loaded for an open retainer can be believed. Pages left over from the previous
/// retainer must never be filed under this one, so the first reading of a visit has to match the game's own item count
/// and stay the same for a second. After that the pages are known to be this retainer's, and changes count at once.
/// </summary>
public sealed class RetainerVisit
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);

    // More kinds of item than this vanishing between two looks isn't a player at work; the game is closing the pages.
    private const int MostTakenAtOnce = 5;

    private StockItem[]? pending;
    private StockItem[]? accepted;
    private DateTimeOffset pendingSince;
    private DateTimeOffset openedAt;

    public ulong RetainerId { get; private set; }

    /// <summary>Items were still moving at the last look, after this visit's contents had been read.</summary>
    public bool Unsettled { get; private set; }

    /// <summary>Starts a new visit if a different retainer is open. Returns whether it has been open long enough to read.</summary>
    public bool Open(ulong retainerId, DateTimeOffset now)
    {
        if (RetainerId != retainerId)
        {
            Close();
            RetainerId = retainerId;
            openedAt = now;
        }
        return now - openedAt >= Settle;
    }

    public void Close()
    {
        RetainerId = 0;
        pending = accepted = null;
        Unsettled = false;
    }

    /// <summary>The pages aren't all loaded. That's normal at both ends of a visit, so nothing is decided from it.</summary>
    public void NotLoaded() => pending = null;

    /// <summary>An item is on its way in or out.</summary>
    public void Moving()
    {
        pending = null;
        Unsettled = accepted != null;
    }

    /// <summary>Whether this reading can be recorded.</summary>
    /// <param name="slots">How many page slots are filled.</param>
    /// <param name="gameCount">The game's own item count for the retainer.</param>
    public bool Read(StockItem[] items, int slots, int gameCount, DateTimeOffset now)
    {
        if (accepted != null && accepted.Length - items.Length <= MostTakenAtOnce) return Accept(items);
        if (slots != gameCount)
        {
            pending = null;
            return false;
        }
        if (pending == null || !StockSnapshot.SameItems(pending, items))
        {
            pending = items;
            pendingSince = now;
            return false;
        }
        return now - pendingSince >= Settle && Accept(items);
    }

    private bool Accept(StockItem[] items)
    {
        accepted = items;
        Unsettled = false;
        return true;
    }
}

/// <summary>
/// Catches data the game still has loaded from the character you were on before. A retainer belongs to one character, so
/// a list holding one already seen on another character this session is left over.
/// </summary>
public sealed class RosterGuard
{
    private readonly Dictionary<ulong, ulong> owners = [];

    public bool Accept(ulong characterId, IReadOnlyCollection<ulong> retainers)
    {
        if (retainers.Any(id => owners.TryGetValue(id, out var owner) && owner != characterId)) return false;
        foreach (var id in retainers) owners[id] = characterId;
        return true;
    }
}

/// <summary>
/// The same for the saddlebag, which has no owner to check: after a character change, contents that are empty or match the
/// last character's are ignored until the game unloads them or they change.
/// </summary>
public sealed class SaddlebagGuard
{
    private StockItem[]? last;
    private StockItem[]? leftover;

    public void CharacterChanged()
    {
        leftover = last ?? leftover;
        last = null;
    }

    public void Unloaded() => leftover = null;

    public bool Accept(StockItem[] items)
    {
        if (leftover != null && (items.Length == 0 || StockSnapshot.SameItems(leftover, items))) return false;
        leftover = null;
        last = items;
        return true;
    }
}
