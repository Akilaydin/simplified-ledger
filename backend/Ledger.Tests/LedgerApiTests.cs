using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Ledger.Tests;

public sealed class LedgerApiTests(ApiFixture fixture, ITestOutputHelper output) : IClassFixture<ApiFixture>, IAsyncLifetime
{
    private HttpClient Client => fixture.Client;
    public Task InitializeAsync() => fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    public sealed record Balance(string Currency, long BookedMinor, long ReservedMinor, long AvailableMinor);
    public sealed record Entry(string Reference, long AmountMinor, string Status, DateTime CreatedAt, DateTime UpdatedAt);

    private Task<HttpResponseMessage> Create(string reference, long amountMinor) =>
        Client.PostAsJsonAsync("/api/suspenses", new { reference, amountMinor });

    private Task<HttpResponseMessage> Transition(string reference, string action) =>
        Client.PostAsync($"/api/suspenses/{Uri.EscapeDataString(reference)}/{action}", null);

    private async Task<Entry> Success(Task<HttpResponseMessage> request, HttpStatusCode expected)
    {
        using var response = await request;
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Entry>())!;
    }

    private async Task Rejected(Task<HttpResponseMessage> request, HttpStatusCode expected)
    {
        using var response = await request;
        Assert.Equal(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("error").GetString()));
        Assert.DoesNotContain("stackTrace", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Npgsql", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", body, StringComparison.OrdinalIgnoreCase);
    }

    private async Task AssertState(long booked, long reserved, int count)
    {
        var balance = (await Client.GetFromJsonAsync<Balance>("/api/ledger"))!;
        var rows = (await Client.GetFromJsonAsync<Entry[]>("/api/suspenses"))!;
        Assert.Equal(new Balance("EUR", booked, reserved, booked - reserved), balance);
        Assert.Equal(count, rows.Length);
        Assert.Equal(count, rows.Select(x => x.Reference).Distinct().Count());
        Assert.Equal(balance.ReservedMinor, rows.Where(x => x.Status == "Suspense").Sum(x => x.AmountMinor));
        Assert.Equal(balance.BookedMinor, 100000L - rows.Where(x => x.Status == "Committed").Sum(x => x.AmountMinor));
        Assert.True(balance.AvailableMinor >= 0);
        Assert.All(rows, x => Assert.True(x.AmountMinor > 0));
    }

    [Fact]
    public async Task Lifecycle_and_history()
    {
        await AssertState(100000, 0, 0);
        var first = await Success(Create("TX-001", 20000), HttpStatusCode.Created);
        Assert.Equal(("TX-001", 20000L, "Suspense"), (first.Reference, first.AmountMinor, first.Status));
        await AssertState(100000, 20000, 1);
        Assert.Equal("Unwound", (await Success(Transition("TX-001", "unwind"), HttpStatusCode.OK)).Status);
        await AssertState(100000, 0, 1);
        await Success(Create("TX-002", 20000), HttpStatusCode.Created);
        await Success(Create("TX-003", 30000), HttpStatusCode.Created);
        await AssertState(100000, 50000, 3);
        Assert.Equal("Committed", (await Success(Transition("TX-002", "commit"), HttpStatusCode.OK)).Status);
        await AssertState(80000, 30000, 3);
        await Success(Transition("TX-003", "unwind"), HttpStatusCode.OK);
        await AssertState(80000, 0, 3);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("{\"reference\":null,\"amountMinor\":1}")]
    [InlineData("{\"reference\":1,\"amountMinor\":1}")]
    [InlineData("{\"reference\":\"\",\"amountMinor\":1}")]
    [InlineData("{\"reference\":\"  \",\"amountMinor\":1}")]
    [InlineData("{\"reference\":\"TX\",\"amountMinor\":null}")]
    [InlineData("{\"reference\":\"TX\",\"amountMinor\":1.1}")]
    [InlineData("{\"reference\":\"TX\",\"amountMinor\":1.0}")]
    [InlineData("{\"reference\":\"TX\",\"amountMinor\":\"1\"}")]
    [InlineData("{\"reference\":\"TX\",\"amountMinor\":true}")]
    [InlineData("{\"reference\":\"TX\",\"amountMinor\":0}")]
    [InlineData("{\"reference\":\"TX\",\"amountMinor\":-1}")]
    [InlineData("{\"reference\":\"TX\",\"amountMinor\":9223372036854775808}")]
    [InlineData("{\"reference\":\"TX\"}")]
    [InlineData("{\"amountMinor\":1}")]
    public async Task Invalid_creation_does_not_change_state(string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        await Rejected(Client.PostAsync("/api/suspenses", content), HttpStatusCode.BadRequest);
        await AssertState(100000, 0, 0);
    }

    [Theory]
    [InlineData("order/1")]
    [InlineData("order%2F1")]
    [InlineData("order%252F1")]
    [InlineData("order\\1")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a b")]
    [InlineData(" A")]
    [InlineData("A ")]
    [InlineData("a?b")]
    [InlineData("a#b")]
    [InlineData("a+b")]
    [InlineData("a:b")]
    [InlineData("a\n")]
    [InlineData("é")]
    public async Task Unsupported_references_are_rejected_before_reservation(string reference)
    {
        await Success(Create("existing", 37), HttpStatusCode.Created);
        await Rejected(Create(reference, 200), HttpStatusCode.BadRequest);
        await AssertState(100000, 37, 1);
    }

    [Fact]
    public async Task Reference_length_boundary_and_exact_round_trip()
    {
        var maxLength = new string('A', 128);
        await Rejected(Create(maxLength + "A", 1), HttpStatusCode.BadRequest);
        await AssertState(100000, 0, 0);

        // These are distinct, accepted references, not normalized or compared case-insensitively.
        var cases = new[] { "order-1", "order_1", "order.1", "order~1", "ORDER-1", ".hidden", "...", maxLength };
        for (var i = 0; i < cases.Length; i++)
        {
            var created = await Success(Create(cases[i], i + 1), HttpStatusCode.Created);
            Assert.Equal(cases[i], created.Reference);
            Assert.Equal(i + 1L, created.AmountMinor);
        }
        await AssertState(100000, 36, cases.Length);
        // Ambiguous encoded spellings must not accidentally address a different accepted key.
        await Rejected(Transition("order%2F1", "commit"), HttpStatusCode.BadRequest);
        await Rejected(Transition("order%2F1", "unwind"), HttpStatusCode.BadRequest);
        await AssertState(100000, 36, cases.Length);

        for (var i = 0; i < cases.Length; i++)
        {
            var action = i % 2 == 0 ? "commit" : "unwind";
            var result = await Success(Transition(cases[i], action), HttpStatusCode.OK);
            Assert.Equal(cases[i], result.Reference);
            Assert.Equal(i + 1L, result.AmountMinor);
            Assert.Equal(i % 2 == 0 ? "Committed" : "Unwound", result.Status);
            Assert.Equal(result, await Success(Transition(cases[i], action), HttpStatusCode.OK));
        }
        await AssertState(99984, 0, cases.Length);
        var history = (await Client.GetFromJsonAsync<Entry[]>("/api/suspenses"))!;
        for (var i = 0; i < cases.Length; i++)
        {
            var row = Assert.Single(history, x => x.Reference == cases[i]);
            Assert.Equal(i % 2 == 0 ? "Committed" : "Unwound", row.Status);
            Assert.Equal(i + 1L, row.AmountMinor);
        }
    }

    [Fact]
    public async Task Rejections_have_no_financial_effect()
    {
        await Rejected(Transition("unknown", "commit"), HttpStatusCode.NotFound);
        await Rejected(Transition("unknown", "unwind"), HttpStatusCode.NotFound);
        await Rejected(Transition(" ", "commit"), HttpStatusCode.BadRequest);
        await Rejected(Transition("", "unwind"), HttpStatusCode.BadRequest);
        await Rejected(Create("too-big", long.MaxValue), HttpStatusCode.Conflict);
        await Success(Create("A", 100000), HttpStatusCode.Created);
        await Rejected(Create("A", 1), HttpStatusCode.Conflict);
        await Rejected(Create("B", 1), HttpStatusCode.Conflict);
        await AssertState(100000, 100000, 1);
        await Success(Transition("A", "commit"), HttpStatusCode.OK);
        await Rejected(Transition("A", "unwind"), HttpStatusCode.Conflict);
        await AssertState(0, 0, 1);
    }

    [Fact]
    public async Task Idempotency_including_final_states_and_rejected_creation()
    {
        var a = await Success(Create("A", 100000), HttpStatusCode.Created);
        Assert.Equal(a, await Success(Create("A", 100000), HttpStatusCode.OK));
        await Rejected(Create("B", 50000), HttpStatusCode.Conflict);
        var unwound = await Success(Transition("A", "unwind"), HttpStatusCode.OK);
        Assert.Equal("Unwound", unwound.Status);
        Assert.Equal(unwound, await Success(Transition("A", "unwind"), HttpStatusCode.OK));
        Assert.Equal(unwound, await Success(Create("A", 100000), HttpStatusCode.OK));
        await Rejected(Transition("A", "commit"), HttpStatusCode.Conflict);
        await Success(Create("B", 50000), HttpStatusCode.Created);
        var committed = await Success(Transition("B", "commit"), HttpStatusCode.OK);
        Assert.Equal("Committed", committed.Status);
        Assert.Equal(committed, await Success(Transition("B", "commit"), HttpStatusCode.OK));
        Assert.Equal(committed, await Success(Create("B", 50000), HttpStatusCode.OK));
        await Rejected(Create("B", 1), HttpStatusCode.Conflict);
        await AssertState(50000, 0, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Competing_creations(bool sameReference)
    {
        var responses = await Race(() => Create("A", 100000), () => Create(sameReference ? "A" : "B", 100000));
        try
        {
            Assert.Equal(new[] { sameReference ? 200 : 201, sameReference ? 201 : 409 }, responses.Select(x => (int)x.StatusCode).Order().ToArray());
            await AssertState(100000, 100000, 1);
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [Fact]
    public async Task Commit_and_unwind_cannot_both_win()
    {
        await Success(Create("A", 20000), HttpStatusCode.Created);
        var responses = await Race(() => Transition("A", "commit"), () => Transition("A", "unwind"));
        try
        {
            Assert.Equal(new[] { 200, 409 }, responses.Select(x => (int)x.StatusCode).Order().ToArray());
            var committed = responses[0].IsSuccessStatusCode;
            var winner = (await responses.Single(x => x.IsSuccessStatusCode).Content.ReadFromJsonAsync<Entry>())!;
            Assert.Equal(committed ? "Committed" : "Unwound", winner.Status);
            Assert.Equal(winner, await Success(Create("A", 20000), HttpStatusCode.OK));
            Assert.Equal(winner, await Success(Transition("A", committed ? "commit" : "unwind"), HttpStatusCode.OK));
            await AssertState(committed ? 80000 : 100000, 0, 1);
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    private static async Task<HttpResponseMessage[]> Race(params Func<Task<HttpResponseMessage>>[] requests)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = requests.Select(async request => { await gate.Task; return await request(); }).ToArray();
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Thousand_records_and_ten_concurrent_requests()
    {
        for (var i = 0; i < 1000; i++)
            await Success(Create($"LOAD-{i:D4}", 1), HttpStatusCode.Created);
        await AssertState(100000, 1000, 1000);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 10).Select(async i =>
        {
            await gate.Task;
            var watch = Stopwatch.StartNew();
            using var response = (i % 3) switch
            {
                0 => await Client.GetAsync("/api/suspenses"),
                1 => await Client.GetAsync("/api/ledger"),
                _ => await Create($"LOAD-{i:D4}", 1)
            };
            var body = await response.Content.ReadAsByteArrayAsync();
            watch.Stop();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(body);
            if (i % 3 == 0) Assert.Equal(1000, json.RootElement.GetArrayLength());
            else if (i % 3 == 1) Assert.Equal(99000, json.RootElement.GetProperty("availableMinor").GetInt64());
            else Assert.Equal("Suspense", json.RootElement.GetProperty("status").GetString());
            return watch.Elapsed.TotalMilliseconds;
        }).ToArray();
        gate.SetResult();
        var times = await Task.WhenAll(tasks);
        var fraction = times.Count(x => x <= 5000) / (double)times.Length;
        output.WriteLine($"NFR-02: {times.Length} requests; {fraction:P0} <= 5000 ms; min={times.Min():F2} ms; max={times.Max():F2} ms; times=[{string.Join(", ", times.Select(x => x.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)))}] ms");
        Assert.True(fraction >= 0.95);
        await AssertState(100000, 1000, 1000);
    }

    [Fact]
    public async Task Financial_operations_are_audited_in_json_logs()
    {
        const string reference = "LOG-CASE";
        await Success(Create(reference, 20), HttpStatusCode.Created);
        await Success(Create(reference, 20), HttpStatusCode.OK);
        await Rejected(Create(reference, 21), HttpStatusCode.Conflict);
        await Rejected(Transition("LOG-MISSING", "commit"), HttpStatusCode.NotFound);
        using var content = new StringContent("{", Encoding.UTF8, "application/json");
        await Rejected(Client.PostAsync("/api/suspenses", content), HttpStatusCode.BadRequest);
        await Rejected(Client.PostAsync("/api/suspenses/unknown/action", null), HttpStatusCode.NotFound);
        await Success(Transition(reference, "commit"), HttpStatusCode.OK);
        for (var i = 0; i < 40 && !HasLog(reference, "committed", 200); i++) await Task.Delay(50);
        Assert.True(HasLog(reference, "created", 201));
        Assert.True(HasLog(reference, "replayed", 200));
        Assert.True(HasLog(reference, "rejected", 409));
        Assert.True(HasLog("LOG-MISSING", "rejected", 404));
        Assert.True(HasLog(null, "rejected", 400, "invalid_json"));
        Assert.True(HasLog(null, "rejected", 404, "http_rejection"));
        Assert.True(HasLog(reference, "committed", 200));
    }

    private bool HasLog(string? reference, string outcome, int statusCode, string? reason = null)
    {
        foreach (var line in fixture.Logs)
        {
            if (!line.StartsWith('{')) continue;
            using var json = JsonDocument.Parse(line);
            if (!json.RootElement.TryGetProperty("State", out var state)
                || !state.TryGetProperty("Outcome", out var actualOutcome)
                || actualOutcome.GetString() != outcome
                || !state.TryGetProperty("Reference", out var actualReference)
                || actualReference.GetString() != reference
                || !state.TryGetProperty("StatusCode", out var actualStatus)
                || actualStatus.GetInt32() != statusCode) continue;
            if (reason is null || state.GetProperty("Reason").GetString() == reason) return true;
        }
        return false;
    }
}
