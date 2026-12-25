using System.Collections.Concurrent;
using System.Diagnostics;
using Npgsql;
using Xunit;

namespace Ledger.Tests;

public sealed class ApiFixture : IAsyncLifetime
{
    private Process? _process;
    public ConcurrentQueue<string> Logs { get; } = new();
    public HttpClient Client { get; } = new() { BaseAddress = new Uri("http://127.0.0.1:18080"), Timeout = TimeSpan.FromSeconds(30) };
    private readonly string _connectionString = Environment.GetEnvironmentVariable("LEDGER_TEST_CONNECTION")
        ?? throw new InvalidOperationException("Run the tests using docker-compose.test.yml.");

    public async Task InitializeAsync()
    {
        if (new NpgsqlConnectionStringBuilder(_connectionString).Database != "ledger_tests")
            throw new InvalidOperationException("Tests require an isolated ledger_tests database.");

        var dll = Environment.GetEnvironmentVariable("LEDGER_API_DLL") ??
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Ledger.Api/bin/Release/net10.0/Ledger.Api.dll"));
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(dll)!
        };
        start.ArgumentList.Add(dll);
        start.Environment["ConnectionStrings__Ledger"] = _connectionString;
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:18080";
        _process = new Process { StartInfo = start };
        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) Logs.Enqueue(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Logs.Enqueue(e.Data); };
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (!timeout.IsCancellationRequested)
            {
                if (_process.HasExited) break;
                try
                {
                    using var response = await Client.GetAsync("/health", timeout.Token);
                    if (response.IsSuccessStatusCode) return;
                }
                catch (HttpRequestException) { }
                await Task.Delay(250, timeout.Token);
            }
        }
        catch (OperationCanceledException) { }
        await DisposeAsync();
        throw new InvalidOperationException("API failed to start. Logs:\n" + string.Join("\n", Logs));
    }

    public async Task ResetAsync()
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            "TRUNCATE suspenses; UPDATE ledger SET booked_minor=100000,reserved_minor=0 WHERE id=1", connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public Task DisposeAsync()
    {
        Client.Dispose();
        if (_process is not null)
        {
            if (!_process.HasExited) { _process.Kill(entireProcessTree: true); _process.WaitForExit(); }
            _process.Dispose();
            _process = null;
        }
        return Task.CompletedTask;
    }
}
