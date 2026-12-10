using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.SharePoint.Client;
using SPO2SQL.SharePoint;
using SPO2SQL.SharePoint.Graph;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class GraphListReaderTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public List<(string Url, string? Authorization)> Requests { get; } = [];

        public void Enqueue(string json, HttpStatusCode status = HttpStatusCode.OK, TimeSpan? retryAfter = null)
        {
            _responses.Enqueue(() =>
            {
                var response = new HttpResponseMessage(status)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
                if (retryAfter.HasValue)
                {
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter.Value);
                }

                return response;
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
            return Task.FromResult(_responses.Dequeue()());
        }
    }

    private static GraphListReader CreateReader(
        FakeHandler handler, bool useDelta = false, string? initialDeltaLink = null)
    {
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://graph.microsoft.com/v1.0/")
        };

        return new GraphListReader(
            httpClient,
            () => Task.FromResult("test-token"),
            "https://contoso.sharepoint.com/sites/team",
            "Tasks",
            pageSize: 2,
            useDelta: useDelta,
            initialDeltaLink: initialDeltaLink);
    }

    private static void EnqueueResolution(FakeHandler handler)
    {
        handler.Enqueue("""{"id":"site-1"}""");
        handler.Enqueue("""{"value":[{"id":"list-1","displayName":"Tasks"}]}""");
    }

    private static async Task<List<IReadOnlyList<ISyncItem>>> CollectAsync(GraphListReader reader)
    {
        var pages = new List<IReadOnlyList<ISyncItem>>();
        await foreach (IReadOnlyList<ISyncItem> page in reader.ReadPagesAsync())
        {
            pages.Add(page);
        }

        return pages;
    }

    [Fact]
    public async Task ReadPages_PagesThroughNextLink_AndConvertsFields()
    {
        var handler = new FakeHandler();
        EnqueueResolution(handler);
        handler.Enqueue("""
            {
              "value": [
                {
                  "id": "graph-guid-1",
                  "fields": {
                    "Id": 42,
                    "Title": "Hello",
                    "Score": 1.5,
                    "Active": true,
                    "Owner": { "id": 5, "lookupValue": "Ana" },
                    "Link": { "url": "https://x.example", "description": "X" },
                    "Lead": { "email": "ana@contoso.com", "displayName": "Ana" }
                  }
                },
                {
                  "id": "graph-guid-2",
                  "fields": {
                    "Id": 43,
                    "Title": "Second",
                    "Tags": ["a", "b"],
                    "Category": { "id": 7, "lookupValue": "Cat" }
                  }
                }
              ],
              "@odata.nextLink": "https://graph.microsoft.com/v1.0/sites/site-1/lists/list-1/items?$expand=fields&$skiptoken=abc123"
            }
            """);
        handler.Enqueue("""
            {
              "value": [
                { "id": "graph-guid-3", "fields": { "Id": 44, "Title": "Third" } }
              ]
            }
            """);

        GraphListReader reader = CreateReader(handler);
        List<IReadOnlyList<ISyncItem>> pages = await CollectAsync(reader);

        pages.Should().HaveCount(2);
        pages[0].Should().HaveCount(2);
        pages[1].Should().HaveCount(1);

        ISyncItem first = pages[0][0];
        first.Id.Should().Be(42);
        first["Title"].Should().Be("Hello");
        first["Score"].Should().Be(1.5d);
        first["Active"].Should().Be(true);
        first["Owner"].Should().BeOfType<FieldLookupValue>()
            .Which.LookupId.Should().Be(5);
        // LookupValue is read-only on CSOM's FieldLookupValue and unused by
        // the pipeline (only LookupId is consumed), so it is not asserted.
        first["Link"].Should().BeOfType<FieldUrlValue>()
            .Which.Url.Should().Be("https://x.example");
        first["Lead"].Should().Be("ana@contoso.com");

        pages[0][1]["Tags"].Should().Be("a; b");
        pages[1][0]["Title"].Should().Be("Third");

        handler.Requests.Should().HaveCount(4);
        handler.Requests.Should().OnlyContain(r => r.Authorization == "Bearer test-token");
        handler.Requests[2].Url.Should().Contain("$expand=fields").And.Contain("$top=2");
        handler.Requests[3].Url.Should().Be(
            "https://graph.microsoft.com/v1.0/sites/site-1/lists/list-1/items?$expand=fields&$skiptoken=abc123");
    }

    [Fact]
    public async Task ReadPages_WithDelta_CapturesDeltaLink()
    {
        var handler = new FakeHandler();
        EnqueueResolution(handler);
        handler.Enqueue("""
            {
              "value": [
                { "id": "graph-guid-1", "fields": { "Id": 42, "Title": "Hello" } }
              ],
              "@microsoft.graph.deltaLink": "https://graph.microsoft.com/v1.0/sites/site-1/lists/list-1/items/delta?$deltatoken=xyz"
            }
            """);

        GraphListReader reader = CreateReader(handler, useDelta: true);
        List<IReadOnlyList<ISyncItem>> pages = await CollectAsync(reader);

        pages.Should().ContainSingle(page => page.Count == 1);
        reader.DeltaLink.Should().Be(
            "https://graph.microsoft.com/v1.0/sites/site-1/lists/list-1/items/delta?$deltatoken=xyz");
        handler.Requests[2].Url.Should().Contain("/items/delta?");
    }

    [Fact]
    public async Task ReadPages_WithInitialDeltaLink_RequestsItVerbatim()
    {
        const string deltaLink =
            "https://graph.microsoft.com/v1.0/sites/site-1/lists/list-1/items/delta?$deltatoken=xyz";

        var handler = new FakeHandler();
        EnqueueResolution(handler);
        handler.Enqueue("""
            {
              "value": [
                { "id": "graph-guid-1", "fields": { "Id": 42, "Title": "Changed" } }
              ],
              "@microsoft.graph.deltaLink": "https://graph.microsoft.com/v1.0/sites/site-1/lists/list-1/items/delta?$deltatoken=next"
            }
            """);

        GraphListReader reader = CreateReader(handler, useDelta: true, initialDeltaLink: deltaLink);
        List<IReadOnlyList<ISyncItem>> pages = await CollectAsync(reader);

        pages[0][0]["Title"].Should().Be("Changed");
        handler.Requests[2].Url.Should().Be(deltaLink);
        reader.DeltaLink.Should().EndWith("$deltatoken=next");
    }

    [Fact]
    public async Task ReadPages_WhenThrottled_RetriesUsingRetryAfter()
    {
        var handler = new FakeHandler();
        EnqueueResolution(handler);
        handler.Enqueue("{}", HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.Zero);
        handler.Enqueue("""
            {
              "value": [
                { "id": "graph-guid-1", "fields": { "Id": 42, "Title": "Hello" } }
              ]
            }
            """);

        GraphListReader reader = CreateReader(handler);
        List<IReadOnlyList<ISyncItem>> pages = await CollectAsync(reader);

        pages.Should().ContainSingle(page => page.Count == 1);
        handler.Requests.Should().HaveCount(4);
    }

    [Fact]
    public async Task ReadPages_WithDelta_SkipsTombstoneItems()
    {
        var handler = new FakeHandler();
        EnqueueResolution(handler);
        handler.Enqueue("""
            {
              "value": [
                { "id": "graph-guid-1", "fields": { "Id": 42, "Title": "Kept" } },
                { "id": "graph-guid-2", "deleted": { "state": "deleted" } }
              ],
              "@microsoft.graph.deltaLink": "https://graph.microsoft.com/v1.0/sites/site-1/lists/list-1/items/delta?$deltatoken=xyz"
            }
            """);

        GraphListReader reader = CreateReader(handler, useDelta: true);
        List<IReadOnlyList<ISyncItem>> pages = await CollectAsync(reader);

        pages.Should().ContainSingle();
        pages[0].Should().ContainSingle(item => item.Id == 42);
    }

    [Fact]
    public async Task ReadPages_WithExpiredDeltaToken_ResyncsOnce()
    {
        const string expiredLink =
            "https://graph.microsoft.com/v1.0/sites/site-1/lists/list-1/items/delta?$deltatoken=expired";

        var handler = new FakeHandler();
        EnqueueResolution(handler);
        handler.Enqueue("{}", HttpStatusCode.Gone);
        handler.Enqueue("""
            {
              "value": [
                { "id": "graph-guid-1", "fields": { "Id": 42, "Title": "Resynced" } }
              ],
              "@microsoft.graph.deltaLink": "https://graph.microsoft.com/v1.0/sites/site-1/lists/list-1/items/delta?$deltatoken=fresh"
            }
            """);

        GraphListReader reader = CreateReader(handler, useDelta: true, initialDeltaLink: expiredLink);
        List<IReadOnlyList<ISyncItem>> pages = await CollectAsync(reader);

        pages[0][0]["Title"].Should().Be("Resynced");
        handler.Requests[2].Url.Should().Be(expiredLink);
        handler.Requests[3].Url.Should().Contain("/items/delta?");
        reader.DeltaLink.Should().EndWith("$deltatoken=fresh");
    }

    [Fact]
    public async Task ReadPages_WithNonIntegerLookupId_Throws()
    {
        var handler = new FakeHandler();
        EnqueueResolution(handler);
        handler.Enqueue("""
            {
              "value": [
                {
                  "id": "graph-guid-1",
                  "fields": { "Id": 42, "Owner": { "id": "not-an-int", "lookupValue": "Ana" } }
                }
              ]
            }
            """);

        GraphListReader reader = CreateReader(handler);

        Func<Task> act = async () => await CollectAsync(reader);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*non-integer id*");
    }

    [Fact]
    public void GetSharePointScope_DerivesHostScope()
    {
        SPOUser.GetSharePointScope("https://contoso.sharepoint.com/sites/team")
            .Should().Be("https://contoso.sharepoint.com/.default");
    }
}
