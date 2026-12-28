using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Bagcheck.Core.Market;

/// <summary>What came back for a batch of items: a snapshot, or the reason there isn't one, for each item asked for.</summary>
public sealed record MarketBatch(IReadOnlyDictionary<uint, MarketSnapshot> Found, IReadOnlyDictionary<uint, string> Failed);

/// <summary>
/// Reads market data from Universalis, up to <see cref="MaxBatch"/> items a request. Requests go out one at a time and
/// at most one per second, retries included, and answers are cached for two minutes. The caller owns the
/// <see cref="HttpClient"/>.
/// </summary>
public sealed class UniversalisClient(
    HttpClient http,
    string userAgent,
    Func<DateTimeOffset>? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const int MaxBatch = 20;

    private const int Attempts = 3;
    private const int CacheSize = 512;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(2);

    // Asked to wait longer than this, give up and say so instead of holding up every other check.
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Func<TimeSpan, CancellationToken, Task> wait = delay ?? Task.Delay;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<(string Query, uint Item), MarketSnapshot> cache = [];
    private DateTimeOffset nextRequest;

    /// <summary>
    /// Items that can't be read end up in <see cref="MarketBatch.Failed"/>. If Universalis can't be reached at all this
    /// throws <see cref="HttpRequestException"/>, or <see cref="TimeoutException"/> if it never answered.
    /// </summary>
    /// <param name="scope">A world, data centre or region name, as Universalis spells them.</param>
    /// <param name="hq">True for HQ only, false for NQ only, null for both.</param>
    public async Task<MarketBatch> GetAsync(IReadOnlyCollection<uint> itemIds, bool? hq, string scope, int historyCount = 20,
        CancellationToken cancellationToken = default)
    {
        var ids = itemIds.Distinct().ToList();
        if (ids.Count is 0 or > MaxBatch || ids.Contains(0u)) throw new ArgumentOutOfRangeException(nameof(itemIds));
        if (historyCount is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(historyCount));
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 64 || scope.Any(char.IsControl))
            throw new ArgumentException("Expected a world or data centre name.", nameof(scope));

        var query = $"?entries={historyCount}" + (hq is { } q ? $"&hq={q.ToString().ToLowerInvariant()}" : "");
        var cacheKey = scope + query;
        var found = new Dictionary<uint, MarketSnapshot>();
        var failed = new Dictionary<uint, string>();

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var id in ids)
                if (cache.TryGetValue((cacheKey, id), out var cached) && now() - cached.FetchedAt < CacheLifetime)
                    found[id] = cached;
            var missing = ids.Where(id => !found.ContainsKey(id)).ToList();
            if (missing.Count == 0) return new(found, failed);

            using var document = await FetchAsync($"{Uri.EscapeDataString(scope)}/{string.Join(',', missing)}{query}", cancellationToken)
                .ConfigureAwait(false);
            foreach (var id in missing)
            {
                try
                {
                    if (document == null || Find(document.RootElement, id, missing.Count == 1) is not { } data)
                    {
                        failed[id] = "Universalis has no such item.";
                        continue;
                    }
                    Remember((cacheKey, id), found[id] = new MarketSnapshot(scope, now(), data));
                }
                catch (JsonException)
                {
                    failed[id] = "Universalis sent an unexpected response.";
                }
            }
            return new(found, failed);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The answer to one request, or null if Universalis knows none of the items.</summary>
    private async Task<JsonDocument?> FetchAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var pause = nextRequest - now();
            if (pause > LongestWait)
                throw new HttpRequestException($"Universalis is busy and asked to wait. Try again in {Math.Ceiling(pause.TotalMinutes):0} min.");
            if (pause > TimeSpan.Zero) await wait(pause, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            nextRequest = now().AddSeconds(1);

            var backoff = TimeSpan.FromSeconds(1 << (attempt - 1));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://universalis.app/api/v2/" + path);
                request.Headers.UserAgent.ParseAdd(userAgent);
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
                    (int)response.StatusCode >= 500)
                {
                    var retryAfter = response.Headers.RetryAfter;
                    if ((retryAfter?.Delta ?? (retryAfter?.Date - now())) is { } asked && asked > backoff) backoff = asked;
                    nextRequest = now() + backoff;
                    if (attempt < Attempts) continue;
                }
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new HttpRequestException("Universalis sent an unexpected response.");
            }
            catch (HttpRequestException ex) when (ex.StatusCode == null && attempt < Attempts)
            {
                nextRequest = now() + backoff;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The HttpClient's own timeout, not the caller.
                nextRequest = now() + backoff;
                if (attempt >= Attempts) throw new TimeoutException("Universalis didn't answer in time.");
            }
        }
    }

    /// <summary>One item's data. A single item is the whole answer; several are listed under "items".</summary>
    private static MarketData? Find(JsonElement answer, uint itemId, bool single)
    {
        var element = answer;
        if (!single)
        {
            if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Object)
                throw new JsonException("Expected a list of items.");
            if (!items.TryGetProperty(itemId.ToString(), out element)) return null;
        }
        var data = element.Deserialize<MarketData>(JsonSerializerOptions.Web);
        if (data == null || data.ItemID != itemId || data.LastUploadTime < 0 ||
            data.Listings?.Any(l => l is null) == true || data.RecentHistory?.Any(s => s is null) == true)
            throw new JsonException("Unexpected item data.");
        return data;
    }

    private void Remember((string, uint) key, MarketSnapshot snapshot)
    {
        cache.Remove(key);
        if (cache.Count >= CacheSize) cache.Remove(cache.MinBy(entry => entry.Value.FetchedAt).Key);
        cache[key] = snapshot;
    }
}
