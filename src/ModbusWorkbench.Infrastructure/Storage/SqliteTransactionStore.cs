using System.Text.Json;
using Microsoft.Data.Sqlite;
using ModbusWorkbench.Core;

namespace ModbusWorkbench.Infrastructure.Storage;

public sealed class SqliteTransactionStore
{
    private readonly string _path;
    private readonly string _connectionString;
    private readonly object _schemaLock = new();
    private bool _initialized;

    public SqliteTransactionStore(string databasePath)
    {
        _path = Path.GetFullPath(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString();
    }

    public void Append(TransactionRecord transaction)
    {
        var serialized = JsonSerializer.Serialize(transaction);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO transactions (transaction_id, session_id, batch_number, started_at_utc, payload)
            VALUES ($id, $session, $batch, $started, $payload)
            ON CONFLICT(transaction_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$id", FormatGuid(transaction.Id));
        command.Parameters.AddWithValue("$session", FormatGuid(transaction.SessionId));
        command.Parameters.AddWithValue("$batch", transaction.BatchNumber);
        command.Parameters.AddWithValue("$started", transaction.StartedAt.UtcTicks);
        command.Parameters.AddWithValue("$payload", serialized);
        command.ExecuteNonQuery();
    }

    public void DeleteTransactions(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0)
            return;

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM transactions WHERE transaction_id = $id;";
        var idParameter = command.Parameters.Add("$id", SqliteType.Text);
        foreach (Guid id in ids)
        {
            idParameter.Value = FormatGuid(id);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public IReadOnlyList<TransactionRecord> Load(TransactionFilter filter)
    {
        filter.Validate();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var clauses = new List<string>();
        AddSelector("session_id = $session", "$session", filter.SessionId is Guid session ? FormatGuid(session) : null);
        AddSelector("batch_number = $batch", "$batch", filter.BatchNumber);
        AddSelector("started_at_utc >= $from", "$from", filter.From?.UtcTicks);
        AddSelector("started_at_utc <= $to", "$to", filter.To?.UtcTicks);
        var where = clauses.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", clauses);
        command.CommandText = "SELECT payload FROM transactions" + where + " ORDER BY started_at_utc, rowid;";
        using var reader = command.ExecuteReader();
        var transactions = new List<TransactionRecord>();
        while (reader.Read())
        {
            var transaction = JsonSerializer.Deserialize<TransactionRecord>(reader.GetString(0))
                ?? throw new InvalidDataException("A stored transaction has no payload.");
            if (filter.Matches(transaction))
                transactions.Add(transaction);
        }
        return transactions;

        void AddSelector(string clause, string parameter, object? value)
        {
            if (value is null)
                return;

            clauses.Add(clause);
            command.Parameters.AddWithValue(parameter, value);
        }
    }

    private SqliteConnection OpenConnection()
    {
        InitializeSchema();
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void InitializeSchema()
    {
        lock (_schemaLock)
        {
            if (_initialized)
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL;";
            command.ExecuteScalar();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS transactions (
                    transaction_id TEXT NOT NULL PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    batch_number INTEGER NOT NULL,
                    started_at_utc INTEGER NOT NULL,
                    payload TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS transactions_session_batch_time
                    ON transactions (session_id, batch_number, started_at_utc);
                CREATE INDEX IF NOT EXISTS transactions_started_time
                    ON transactions (started_at_utc);
                """;
            command.ExecuteNonQuery();
            _initialized = true;
        }
    }

    private static string FormatGuid(Guid value) => value.ToString("N");
}
