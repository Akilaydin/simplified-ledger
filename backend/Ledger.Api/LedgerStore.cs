using System.Data;
using Npgsql;

public sealed record LedgerBalance(string Currency, long BookedMinor, long ReservedMinor)
{
    public long AvailableMinor => BookedMinor - ReservedMinor;
}

public sealed record Suspense(string Reference, long AmountMinor, string Status, DateTime CreatedAt, DateTime UpdatedAt);
public sealed record OperationResult(int StatusCode, string Outcome, Suspense? Transaction, string? Error = null);

public sealed class LedgerStore(NpgsqlDataSource dataSource)
{
    private const string Columns = "reference, amount_minor, status, created_at, updated_at";
    private const string Schema = """
        SELECT pg_advisory_xact_lock(100001);
        CREATE TABLE IF NOT EXISTS ledger (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            currency TEXT NOT NULL CHECK (currency = 'EUR'),
            booked_minor BIGINT NOT NULL CHECK (booked_minor >= 0),
            reserved_minor BIGINT NOT NULL CHECK (reserved_minor >= 0),
            CHECK (booked_minor >= reserved_minor)
        );
        CREATE TABLE IF NOT EXISTS suspenses (
            reference TEXT PRIMARY KEY,
            amount_minor BIGINT NOT NULL CHECK (amount_minor > 0),
            status TEXT NOT NULL CHECK (status IN ('Suspense', 'Committed', 'Unwound')),
            created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
            updated_at TIMESTAMPTZ NOT NULL DEFAULT now()
        );
        CREATE INDEX IF NOT EXISTS suspenses_history ON suspenses (created_at DESC, reference ASC);
        INSERT INTO ledger (id, currency, booked_minor, reserved_minor)
        VALUES (1, 'EUR', 100000, 0) ON CONFLICT (id) DO NOTHING;
        """;

    public async Task InitializeAsync(ILogger logger, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(ct);
                await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await using var command = new NpgsqlCommand(Schema, connection, transaction);
                await command.ExecuteNonQueryAsync(ct);
                await transaction.CommitAsync(ct);
                return;
            }
            catch (Exception ex) when (attempt < 30 && (ex is TimeoutException || ex is NpgsqlException { IsTransient: true }))
            {
                logger.LogWarning("Database not ready (attempt {Attempt}); retrying", attempt);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    public async Task CheckHealthAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT 1 FROM ledger WHERE id = 1");
        if (await command.ExecuteScalarAsync(ct) is null)
            throw new InvalidOperationException("Ledger not initialized");
    }

    public async Task<LedgerBalance> GetLedgerAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await ReadBalanceAsync(connection, null, ct);
    }

    public async Task<List<Suspense>> ListAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM suspenses ORDER BY created_at DESC, reference ASC");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<Suspense>();
        while (await reader.ReadAsync(ct)) result.Add(ReadSuspense(reader));
        return result;
    }

    public async Task<OperationResult> CreateAsync(string reference, long amount, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var balance = await ReadBalanceAsync(connection, transaction, ct);
        var existing = await FindAsync(connection, transaction, reference, ct);
        if (existing is not null)
        {
            if (existing.AmountMinor != amount)
                return new(409, "reference_conflict", null, "Reference already exists with a different amount.");
            await transaction.CommitAsync(ct);
            return new(200, "replayed", existing);
        }

        if (amount > balance.AvailableMinor)
            return new(409, "insufficient_funds", null, "Insufficient available funds.");

        Suspense created;
        await using (var command = new NpgsqlCommand(
            $"INSERT INTO suspenses (reference, amount_minor, status) VALUES (@ref, @amt, 'Suspense') RETURNING {Columns}",
            connection, transaction))
        {
            command.Parameters.AddWithValue("ref", reference);
            command.Parameters.AddWithValue("amt", amount);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            created = ReadSuspense(reader);
        }
        await UpdateBalanceAsync(connection, transaction, 0, amount, ct);
        await transaction.CommitAsync(ct);
        return new(201, "created", created);
    }

    public async Task<OperationResult> TransitionAsync(string reference, string target, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // All writers acquire this same lock before reading any suspense.
        await ReadBalanceAsync(connection, transaction, ct);
        var existing = await FindAsync(connection, transaction, reference, ct);
        if (existing is null)
            return new(404, "not_found", null, "Transaction not found.");
        if (existing.Status == target)
        {
            await transaction.CommitAsync(ct);
            return new(200, "replayed", existing);
        }
        if (existing.Status != "Suspense")
            return new(409, "incompatible_status", null, "Transaction is already in a different final state.");

        Suspense updated;
        await using (var command = new NpgsqlCommand(
            $"UPDATE suspenses SET status = @status, updated_at = clock_timestamp() WHERE reference = @ref RETURNING {Columns}",
            connection, transaction))
        {
            command.Parameters.AddWithValue("status", target);
            command.Parameters.AddWithValue("ref", reference);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            updated = ReadSuspense(reader);
        }
        var commit = target == "Committed";
        await UpdateBalanceAsync(connection, transaction, commit ? -existing.AmountMinor : 0, -existing.AmountMinor, ct);
        await transaction.CommitAsync(ct);
        return new(200, commit ? "committed" : "unwound", updated);
    }

    private static async Task<LedgerBalance> ReadBalanceAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT currency, booked_minor, reserved_minor FROM ledger WHERE id = 1" + (transaction is null ? "" : " FOR UPDATE"),
            connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Ledger not initialized");
        return new(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static async Task<Suspense?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string reference, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM suspenses WHERE reference = @ref", connection, transaction);
        command.Parameters.AddWithValue("ref", reference);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadSuspense(reader) : null;
    }

    private static Suspense ReadSuspense(NpgsqlDataReader reader) =>
        new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetDateTime(3), reader.GetDateTime(4));

    private static async Task UpdateBalanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long bookedDelta, long reservedDelta, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE ledger SET booked_minor = booked_minor + @booked, reserved_minor = reserved_minor + @reserved WHERE id = 1",
            connection, transaction);
        command.Parameters.AddWithValue("booked", bookedDelta);
        command.Parameters.AddWithValue("reserved", reservedDelta);
        await command.ExecuteNonQueryAsync(ct);
    }
}
