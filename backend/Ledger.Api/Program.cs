using System.Text.Json;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Ledger")
    ?? throw new InvalidOperationException("ConnectionStrings:Ledger is required.")));
builder.Services.AddSingleton<LedgerStore>();
var app = builder.Build();

app.Use(async (context, next) =>
{
    var audit = new OperationAudit();
    context.Items[typeof(OperationAudit)] = audit;
    var financial = HttpMethods.IsPost(context.Request.Method)
        && context.Request.Path.StartsWithSegments("/api/suspenses");
    try
    {
        if (financial && (context.Request.Path.Value is "/api/suspenses//commit" or "/api/suspenses//unwind"))
        {
            await MissingReference(context, context.Request.Path.Value!.EndsWith("/commit") ? "commit" : "unwind").ExecuteAsync(context);
            return;
        }
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        audit.Outcome = "cancelled";
        throw;
    }
    catch (Exception ex)
    {
        audit.Outcome = "failed";
        audit.Reason = "internal_error";
        app.Logger.LogError(ex, "Unhandled request failure {TraceId}", context.TraceIdentifier);
        if (context.Response.HasStarted) throw;
        context.Response.Clear();
        context.Response.StatusCode = 500;
        await context.Response.WriteAsJsonAsync(new { error = "An unexpected error occurred.", code = "internal_error" });
    }
    finally
    {
        if (financial)
        {
            app.Logger.LogInformation(
                "Financial operation {Operation} {Reference} {AmountMinor} {Outcome} {Reason} {StatusCode} {TraceId}",
                audit.Operation ?? context.Request.Path.Value, audit.Reference, audit.AmountMinor,
                audit.Outcome ?? "rejected", audit.Reason ?? (context.Response.StatusCode >= 400 ? "http_rejection" : null),
                context.Response.StatusCode, context.TraceIdentifier);
        }
    }
});

app.UseStatusCodePages(async status =>
{
    var response = status.HttpContext.Response;
    await response.WriteAsJsonAsync(new { error = "Request could not be processed.", code = "http_" + response.StatusCode });
});

app.MapGet("/health", async (LedgerStore store, CancellationToken ct) =>
{
    await store.CheckHealthAsync(ct);
    return Results.Ok(new { status = "healthy" });
});
app.MapGet("/api/ledger", async (LedgerStore store, CancellationToken ct) =>
    Results.Ok(await store.GetLedgerAsync(ct)));
app.MapGet("/api/suspenses", async (LedgerStore store, CancellationToken ct) =>
    Results.Ok(await store.ListAsync(ct)));

app.MapPost("/api/suspenses", async (HttpContext context, LedgerStore store, CancellationToken ct) =>
{
    var audit = (OperationAudit)context.Items[typeof(OperationAudit)]!;
    audit.Operation = "create";
    string? reference;
    long amount;
    try
    {
        using var json = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: ct);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return Error(audit, 400, "invalid_input", "A JSON object is required.");
        if (!root.TryGetProperty("reference", out var r) || r.ValueKind != JsonValueKind.String)
            return Error(audit, 400, "invalid_reference", ReferenceError());
        reference = r.GetString();
        audit.Reference = reference;
        if (!ValidReference(reference))
            return Error(audit, 400, "invalid_reference", ReferenceError());
        if (!root.TryGetProperty("amountMinor", out var a) || a.ValueKind != JsonValueKind.Number
            || !a.TryGetInt64(out amount) || amount <= 0)
            return Error(audit, 400, "invalid_input", "A positive integer amountMinor is required.");
    }
    catch (Exception ex) when (ex is JsonException or InvalidOperationException)
    {
        return Error(audit, 400, "invalid_json", "Invalid JSON request.");
    }
    audit.AmountMinor = amount;
    return Respond(audit, await store.CreateAsync(reference!, amount, ct));
});

app.MapPost("/api/suspenses/{reference}/commit", (HttpContext context, string reference, LedgerStore store, CancellationToken ct) =>
    Transition(context, reference, "Committed", store, ct));
app.MapPost("/api/suspenses/{reference}/unwind", (HttpContext context, string reference, LedgerStore store, CancellationToken ct) =>
    Transition(context, reference, "Unwound", store, ct));
// A missing reference is invalid, not an unknown valid reference.
app.MapPost("/api/suspenses/commit", (HttpContext context) => MissingReference(context, "commit"));
app.MapPost("/api/suspenses/unwind", (HttpContext context) => MissingReference(context, "unwind"));

await app.Services.GetRequiredService<LedgerStore>().InitializeAsync(app.Logger, app.Lifetime.ApplicationStopping);
await app.RunAsync();

// Restrict references to a single, unambiguous URL path segment (RFC 3986 unreserved characters).
// Dot segments are excluded because clients and proxies may normalize them before routing.
static bool ValidReference(string? value) =>
    value is { Length: >= 1 and <= 128 } && value is not "." and not ".."
    && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~');

static string ReferenceError() =>
    "Reference must be 1–128 characters using letters A–Z/a–z, digits, hyphens, underscores, dots or tildes; '.' and '..' are not allowed.";

static IResult MissingReference(HttpContext context, string operation)
{
    var audit = (OperationAudit)context.Items[typeof(OperationAudit)]!;
    audit.Operation = operation;
    return Error(audit, 400, "invalid_reference", ReferenceError());
}

static async Task<IResult> Transition(HttpContext context, string reference, string target, LedgerStore store, CancellationToken ct)
{
    var audit = (OperationAudit)context.Items[typeof(OperationAudit)]!;
    audit.Operation = target == "Committed" ? "commit" : "unwind";
    audit.Reference = reference;
    if (!ValidReference(reference))
        return Error(audit, 400, "invalid_reference", ReferenceError());
    return Respond(audit, await store.TransitionAsync(reference, target, ct));
}

static IResult Respond(OperationAudit audit, OperationResult result)
{
    audit.AmountMinor ??= result.Transaction?.AmountMinor;
    if (result.Transaction is null)
        return Error(audit, result.StatusCode, result.Outcome, result.Error!);
    audit.Outcome = result.Outcome;
    return Results.Json(result.Transaction, statusCode: result.StatusCode);
}

static IResult Error(OperationAudit audit, int status, string code, string message)
{
    audit.Outcome = "rejected";
    audit.Reason = code;
    return Results.Json(new { error = message, code }, statusCode: status);
}

sealed class OperationAudit
{
    public string? Operation { get; set; }
    public string? Reference { get; set; }
    public long? AmountMinor { get; set; }
    public string? Outcome { get; set; }
    public string? Reason { get; set; }
}
