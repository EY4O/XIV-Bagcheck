using System.Net;
using Bagcheck.Core.Market;
using Xunit;

namespace Bagcheck.Core.Tests;

public class UniversalisClientTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static string Item(uint id) =>
        $$"""{"itemID":{{id}},"lastUploadTime":1,"worldUploadTimes":{"34":1},"listings":[{"pricePerUnit":12,"quantity":99,"hq":false,"worldID":34}],"recentHistory":[]}""";

    private static string Items(params uint[] ids) => $$"""{"items":{ {{string.Join(',', ids.Select(id => $"\"{id}\":{Item(id)}"))}} },"unresolvedItems":[]}""";

    /// <summary>Answers any request the way Universalis does: one item on its own, several in a list.</summary>
    private static HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var ids = request.RequestUri!.AbsolutePath.Split('/')[^1].Split(',').Select(uint.Parse).ToArray();
        return Json(ids.Length == 1 ? Item(ids[0]) : Items(ids));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (UniversalisClient Client, FakeHandler Handler, List<TimeSpan> Waits) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        var waits = new List<TimeSpan>();
        var time = DateTimeOffset.UnixEpoch.AddDays(1);
        var client = new UniversalisClient(new HttpClient(handler), "Bagcheck/test", () => time,
            (span, _) => { waits.Add(span); time += span; return Task.CompletedTask; });
        return (client, handler, waits);
    }

    [Fact]
    public async Task QualityIsOnlyFilteredWhenAsked()
    {
        var (client, handler, _) = Create(Answer);
        await client.GetAsync([5057], null, "Aether", cancellationToken: Token);
        await client.GetAsync([5057], true, "Aether", cancellationToken: Token);

        Assert.Equal("https://universalis.app/api/v2/Aether/5057?entries=20", handler.Requests[0].RequestUri!.ToString());
        Assert.EndsWith("&hq=true", handler.Requests[1].RequestUri!.ToString());
        Assert.Contains("Bagcheck/test", handler.Requests[0].Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task SeveralItemsShareARequestAndOnlyMissingOnesAreAskedAgain()
    {
        var (client, handler, _) = Create(Answer);
        var first = await client.GetAsync([1, 2, 3], null, "Aether", cancellationToken: Token);
        var second = await client.GetAsync([2, 3, 4], null, "Aether", cancellationToken: Token);

        Assert.Equal(["/api/v2/Aether/1,2,3", "/api/v2/Aether/4"], handler.Requests.Select(r => r.RequestUri!.AbsolutePath));
        Assert.Equal([1u, 2u, 3u], first.Found.Keys.Order());
        Assert.Same(first.Found[2], second.Found[2]);
        Assert.Equal(34, first.Found[1].Data.Listings![0].WorldID);
        Assert.NotNull(first.Found[1].WorldUploadedAt(34));
    }

    [Fact]
    public async Task RequestsAreSpacedOneSecondApart()
    {
        var (client, handler, waits) = Create(Answer);
        await client.GetAsync([5057], null, "Aether", cancellationToken: Token);
        await client.GetAsync([5058], null, "Aether", cancellationToken: Token);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(1)], waits);
    }

    [Fact]
    public async Task OneBadItemDoesNotLoseTheOthers()
    {
        var (client, _, _) = Create(_ => Json("{\"items\":{\"1\":" + Item(1) + ",\"2\":" + Item(99) + ",\"3\":{\"itemID\":3}}}"));
        var answer = await client.GetAsync([1, 2, 3, 4], null, "Aether", cancellationToken: Token);

        Assert.Equal([1u], answer.Found.Keys);
        Assert.Equal([2u, 3u, 4u], answer.Failed.Keys.Order());
    }

    [Fact]
    public async Task UnknownItemsAreReportedNotRetried()
    {
        var (client, handler, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var answer = await client.GetAsync([5057], null, "Aether", cancellationToken: Token);

        Assert.Contains("no such item", answer.Failed[5057]);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task BusyAnswersAreRetried()
    {
        var calls = 0;
        var (client, handler, _) = Create(r => ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Answer(r));
        var answer = await client.GetAsync([5057], null, "Aether", cancellationToken: Token);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(5057u, answer.Found[5057].Data.ItemID);
    }

    [Fact]
    public async Task ALongRetryAfterGivesUpInsteadOfWaiting()
    {
        var (client, handler, waits) = Create(_ =>
        {
            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new(TimeSpan.FromHours(1));
            return busy;
        });

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync([5057], null, "Aether", cancellationToken: Token));
        Assert.Contains("60 min", error.Message);
        Assert.Single(handler.Requests);
        Assert.Empty(waits);
    }

    [Fact]
    public async Task NoAnswerIsATimeoutNotACancellation()
    {
        var (client, handler, _) = Create(_ => throw new TaskCanceledException());
        await Assert.ThrowsAsync<TimeoutException>(() => client.GetAsync([5057], null, "Aether", cancellationToken: Token));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task BadRequestsAreRefused()
    {
        var (client, _, _) = Create(Answer);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetAsync([5057], null, " ", cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetAsync([], null, "Aether", cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetAsync([0], null, "Aether", cancellationToken: Token));
    }

    [Fact]
    public async Task ACheckSplitsIntoBatchesAndKeepsWhatWorked()
    {
        var (client, handler, _) = Create(r => r.RequestUri!.Query.Contains("hq=true")
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) : Answer(r));
        using var check = new MarketCheck(client, 20);
        await check.Start([.. Enumerable.Range(1, 25).Select(i => new MarketRequest((uint)i, null)), new(7, true)], "Aether");

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal((26, 26, 1), (check.Done, check.Total, check.FailureCount));
        Assert.NotNull(check.For("Aether", new(25, null)));
        Assert.Null(check.For("Aether", new(7, true)));
        Assert.NotNull(check.FailureOf(new(7, true)));
        Assert.NotNull(check.CheckedAt);
    }

    [Fact]
    public async Task ACheckGivesUpWhenUniversalisIsDown()
    {
        var (client, handler, _) = Create(_ => throw new HttpRequestException("down"));
        using var check = new MarketCheck(client, 20);
        await check.Start(Enumerable.Range(1, 200).Select(i => new MarketRequest((uint)i, null)), "Aether");

        Assert.Equal(6, handler.Requests.Count);      // two batches, three tries each
        Assert.Equal(200, check.FailureCount);
    }

    [Fact]
    public async Task ACheckCanBeStopped()
    {
        MarketCheck? check = null;
        var (client, handler, _) = Create(r => { check!.Cancel(); return Answer(r); });
        check = new MarketCheck(client, 20);
        await check.Start(Enumerable.Range(1, 60).Select(i => new MarketRequest((uint)i, null)), "Aether");

        Assert.False(check.Running);
        Assert.Single(handler.Requests);
        Assert.Equal(0, check.FailureCount);
    }
}
