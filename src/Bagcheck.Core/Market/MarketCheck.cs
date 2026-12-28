using System.Collections.Concurrent;

namespace Bagcheck.Core.Market;

/// <param name="Hq">True for HQ only, null for both qualities.</param>
public readonly record struct MarketRequest(uint ItemId, bool? Hq);

public sealed record MarketFailure(MarketRequest Request, string Reason);

/// <summary>
/// One "Check prices" button: fetches a set of items in the background and keeps what came back until the next check. One
/// item failing never loses the others, and the check gives up early when Universalis can't be reached.
/// </summary>
public sealed class MarketCheck(UniversalisClient client, int historyCount, Func<DateTimeOffset>? clock = null) : IDisposable
{
    // Two requests in a row that got nowhere (each already retried) mean the rest would too.
    private const int GiveUpAfter = 2;

    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<(string Scope, MarketRequest Request), MarketSnapshot> results = new();
    private readonly ConcurrentDictionary<MarketRequest, string> failures = new();
    private CancellationTokenSource? cancel;
    private Task running = Task.CompletedTask;
    private DateTimeOffset checkedAt;
    private int total;
    private int done;

    public bool Running => !running.IsCompleted;
    public bool Stopping => Running && cancel is { IsCancellationRequested: true };
    public int Total => total;
    public int Done => Volatile.Read(ref done);

    /// <summary>The world or data centre of the last check.</summary>
    public string Scope { get; private set; } = "";

    /// <summary>When the last finished check ended; null while one is running or if none has.</summary>
    public DateTimeOffset? CheckedAt => Running || checkedAt == default ? null : checkedAt;

    public int FailureCount => failures.Count;
    public string? FailureOf(MarketRequest request) => failures.GetValueOrDefault(request);
    public IReadOnlyList<MarketFailure> Failures => failures.Select(f => new MarketFailure(f.Key, f.Value)).ToList();

    public MarketSnapshot? For(string scope, MarketRequest request) => results.GetValueOrDefault((scope, request));

    /// <summary>Starts a check unless one is running. The task never faults.</summary>
    public Task Start(IEnumerable<MarketRequest> requests, string scope)
    {
        if (Running || scope.Length == 0) return running;
        var todo = requests.Distinct().ToList();
        results.Clear();
        failures.Clear();
        total = todo.Count;
        done = 0;
        checkedAt = default;
        if (todo.Count == 0) return running;

        Scope = scope;
        cancel?.Dispose();
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        return running = Task.Run(() => RunAsync(todo, scope, token));
    }

    public void Cancel() => cancel?.Cancel();

    private async Task RunAsync(List<MarketRequest> todo, string scope, CancellationToken token)
    {
        var inARow = 0;
        foreach (var batch in todo.GroupBy(r => r.Hq).SelectMany(g => g.Chunk(UniversalisClient.MaxBatch)))
        {
            if (inARow >= GiveUpAfter)
            {
                Fail(batch, "Skipped: Universalis can't be reached.");
                continue;
            }
            try
            {
                var answer = await client.GetAsync(batch.Select(r => r.ItemId).ToList(), batch[0].Hq, scope, historyCount, token)
                    .ConfigureAwait(false);
                inARow = 0;
                foreach (var request in batch)
                {
                    if (answer.Found.TryGetValue(request.ItemId, out var snapshot)) results[(scope, request)] = snapshot;
                    else failures[request] = answer.Failed.GetValueOrDefault(request.ItemId, "No answer.");
                }
                Interlocked.Add(ref done, batch.Length);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                inARow++;
                Fail(batch, ex.GetBaseException().Message);
            }
        }
        checkedAt = now();
    }

    private void Fail(MarketRequest[] batch, string reason)
    {
        foreach (var request in batch) failures[request] = reason;
        Interlocked.Add(ref done, batch.Length);
    }

    // The token source is left alone: a request being cancelled may still be looking at it.
    public void Dispose() => Cancel();
}
