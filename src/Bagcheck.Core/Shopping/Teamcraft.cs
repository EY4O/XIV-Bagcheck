using System.Globalization;
using System.Text.RegularExpressions;

namespace Bagcheck.Core.Shopping;

/// <param name="Section">The Teamcraft panel the line came from, or null for lines before any heading.</param>
public sealed record TeamcraftLine(int Quantity, string Name, string? Section);

/// <summary>
/// Text from Teamcraft's "Copy as text" button: a panel heading (usually ending in " :"), then one "3x Item name" line
/// per item. Several panels can be pasted at once, and an item named twice is added together. Bullets in front of a line
/// and separators in an amount ("1,000x") are accepted too.
/// </summary>
public sealed record TeamcraftText(IReadOnlyList<TeamcraftLine> Lines, IReadOnlyList<string> Rejected)
{
    private static readonly Regex Row = new(@"^(?:[-*\u2022]\s*)?([0-9]{1,3}(?:[.,'\u00A0\u202F][0-9]{3})+|[0-9]+)\s*[x\u00D7]\s+(.+)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Not a line we can read, but not a heading either: it has an amount at the start or the end.
    private static readonly Regex LooksLikeItem = new(@"^\W*[0-9]|\bx\s*[0-9]+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static TeamcraftText Parse(string text)
    {
        var raw = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.Trim()).ToArray();
        var lines = new List<TeamcraftLine>();
        var rejected = new List<string>();
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string? section = null;

        for (var i = 0; i < raw.Length; i++)
        {
            var line = raw[i];
            if (line.Length == 0) continue;

            var match = Row.Match(line);
            if (match.Success)
            {
                if (!int.TryParse(string.Concat(match.Groups[1].Value.Where(char.IsAsciiDigit)), NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) || quantity < 1)
                {
                    rejected.Add($"{line} (the amount must be a whole number from 1)");
                    continue;
                }
                var name = match.Groups[2].Value.Trim();
                if (byName.TryGetValue(name, out var index))
                    lines[index] = lines[index] with { Quantity = (int)Math.Min((long)lines[index].Quantity + quantity, int.MaxValue) };
                else
                {
                    byName[name] = lines.Count;
                    lines.Add(new(quantity, name, section));
                }
                continue;
            }

            // A heading ends in a colon, or is plain text followed by an item line.
            var next = raw.Skip(i + 1).FirstOrDefault(l => l.Length > 0);
            if (line.EndsWith(':') || (next != null && Row.IsMatch(next) && !LooksLikeItem.IsMatch(line)))
            {
                section = line.TrimEnd(':').TrimEnd();
                continue;
            }
            rejected.Add($"{line} (not a \"3x Item name\" line)");
        }
        return new(lines, rejected);
    }
}

public enum ImportStatus { Ready, Craftable, NotMarketable, Unknown, TooMany }

/// <summary>A pasted line matched against the game's items.</summary>
public sealed record ImportRow(string Name, int Quantity, string? Section, uint ItemId, ImportStatus Status)
{
    public bool Importable => Status is ImportStatus.Ready or ImportStatus.Craftable;

    /// <summary>Raw materials are ticked to start with; things you'd normally craft are not.</summary>
    public bool TickedByDefault => Status == ImportStatus.Ready;
}

/// <summary>What the game's item sheet says about a pasted name.</summary>
public sealed record ItemMatch(uint ItemId, string Name, bool Marketable, bool Craftable);

public enum ChangeKind { Add, Update, Unchanged, Remove }

public sealed record ImportChange(ChangeKind Kind, uint ItemId, string Name, int Quantity, ShoppingItem? Existing);

public sealed record ImportOutcome(ShoppingGroup Group, int Added, int Updated, int Unchanged, int Removed);

/// <summary>Turns a Teamcraft paste into a shopping list group, or updates the group it came from.</summary>
public static class TeamcraftImport
{
    public static IReadOnlyList<ImportRow> Resolve(TeamcraftText text, Func<string, ItemMatch?> find) => text.Lines
        .Select(line => find(line.Name) is not { } item
            ? new ImportRow(line.Name, line.Quantity, line.Section, 0, ImportStatus.Unknown)
            : new ImportRow(item.Name, line.Quantity, line.Section, item.ItemId,
                !item.Marketable ? ImportStatus.NotMarketable
                : line.Quantity > ShoppingList.MaxNeeded ? ImportStatus.TooMany
                : item.Craftable ? ImportStatus.Craftable
                : ImportStatus.Ready))
        .ToList();

    /// <summary>
    /// What importing the ticked rows would change. Into a new group everything is added. Into an existing group, entries
    /// are matched by item, HQ-only ones included, and entries the paste no longer has are offered for removal.
    /// </summary>
    /// <param name="pasted">Every row of the paste. One that isn't ticked is left alone, not treated as gone.</param>
    public static IReadOnlyList<ImportChange> Plan(ShoppingList list, Guid? groupId, IReadOnlyCollection<ImportRow> pasted,
        IEnumerable<ImportRow> picked)
    {
        var members = groupId is { } id ? list.Items.Where(i => i.GroupId == id).ToList() : [];
        // If an item is in the group in both qualities, the paste updates the any-quality entry.
        var current = members.GroupBy(i => i.ItemId).ToDictionary(g => g.Key, g => g.OrderBy(i => i.HqOnly).First());
        var changes = new List<ImportChange>();
        var seen = new HashSet<uint>();
        foreach (var row in picked.Where(r => r.Importable))
        {
            if (!seen.Add(row.ItemId)) continue;
            changes.Add(current.TryGetValue(row.ItemId, out var existing)
                ? new(existing.Needed == row.Quantity ? ChangeKind.Unchanged : ChangeKind.Update, row.ItemId, row.Name, row.Quantity, existing)
                : new(ChangeKind.Add, row.ItemId, row.Name, row.Quantity, null));
        }
        var still = pasted.Select(r => r.ItemId).ToHashSet();
        changes.AddRange(members.Where(e => !still.Contains(e.ItemId))
            .Select(e => new ImportChange(ChangeKind.Remove, e.ItemId, e.Name, e.Needed, e)));
        return changes;
    }

    /// <summary>
    /// Rows to tick to start with: raw materials, and anything the group already has, so an update keeps its amounts current.
    /// </summary>
    public static bool TickedFor(ShoppingList list, Guid? groupId, ImportRow row) =>
        row.TickedByDefault || (row.Importable && groupId is { } id && list.Items.Any(i => i.GroupId == id && i.ItemId == row.ItemId));

    /// <param name="removeMissing">Remove entries the paste no longer has; otherwise they're left alone.</param>
    public static ImportOutcome Apply(ShoppingList list, Guid? groupId, string name, IReadOnlyList<ImportChange> changes,
        bool removeMissing, DateTimeOffset now)
    {
        var group = groupId is { } id ? list.Groups.FirstOrDefault(g => g.Id == id) : null;
        if (group == null)
        {
            group = new ShoppingGroup { Name = name.Trim(), Source = ShoppingGroup.Teamcraft };
            list.Groups.Add(group);
        }
        group.ImportedAt = now;

        int added = 0, updated = 0, unchanged = 0, removed = 0;
        foreach (var change in changes)
        {
            switch (change.Kind)
            {
                case ChangeKind.Add:
                    list.Items.Add(new ShoppingItem { ItemId = change.ItemId, Name = change.Name, Needed = change.Quantity, GroupId = group.Id });
                    added++;
                    break;
                case ChangeKind.Update:
                    change.Existing!.Needed = change.Quantity;
                    updated++;
                    break;
                case ChangeKind.Unchanged:
                    unchanged++;
                    break;
                case ChangeKind.Remove when removeMissing:
                    list.Items.Remove(change.Existing!);
                    removed++;
                    break;
            }
        }
        return new(group, added, updated, unchanged, removed);
    }
}
