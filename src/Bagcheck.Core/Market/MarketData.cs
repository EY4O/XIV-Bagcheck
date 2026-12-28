using System.Text.Json.Serialization;

namespace Bagcheck.Core.Market;

// Field names follow the Universalis v2 schema: https://docs.universalis.app/api/schema/v2
public sealed record MarketListing(
    [property: JsonRequired] int PricePerUnit,
    [property: JsonRequired] int Quantity,
    [property: JsonRequired] bool Hq,
    int? WorldID = null,
    string? RetainerName = null);

public sealed record MarketSale(
    [property: JsonRequired] int PricePerUnit,
    [property: JsonRequired] int Quantity,
    [property: JsonRequired] bool Hq,
    [property: JsonRequired] long Timestamp);

public sealed record MarketData
{
    [JsonRequired] public uint ItemID { get; init; }

    /// <summary>The newest upload from any world the data covers, or 0 if there has never been one.</summary>
    [JsonRequired] public long LastUploadTime { get; init; }

    /// <summary>Each world's own newest upload. Only sent for a data centre or region.</summary>
    public Dictionary<int, long>? WorldUploadTimes { get; init; }

    public MarketListing[]? Listings { get; init; }
    public MarketSale[]? RecentHistory { get; init; }
}

/// <param name="Scope">The world or data centre the data was asked for.</param>
public sealed record MarketSnapshot(string Scope, DateTimeOffset FetchedAt, MarketData Data)
{
    /// <summary>When any world in the data was last uploaded, or null if there is no data at all.</summary>
    public DateTimeOffset? UploadedAt => Time(Data.LastUploadTime);

    /// <summary>When one world was last uploaded. Worlds in the same answer can be days apart.</summary>
    public DateTimeOffset? WorldUploadedAt(int world) =>
        Data.WorldUploadTimes == null ? UploadedAt : Time(Data.WorldUploadTimes.GetValueOrDefault(world));

    private static DateTimeOffset? Time(long milliseconds) =>
        milliseconds > 0 && milliseconds <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : null;
}
