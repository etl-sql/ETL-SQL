using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Security;
using ETL_SQL.Data;
using Microsoft.Data.Sqlite;

namespace ETL_SQL.Core.Execution;
/// <summary>
/// A high-performance session metadata store powered by SQLite.
/// Replaces ephemeral JSON snapshots with structured, queryable storage.
/// Data is machine-locked using the provided MachineKey entropy.
/// </summary>
public class SqliteSessionMetadataStore : ISessionMetadataStore
{
    private const int MaxSqliteParametersPerCommand = 900;

    /// <summary>The <c>user_version</c> of a session file that holds no readable deleted values.</summary>
    private const int DeletedValuesOverwritten = 1;

    /// <summary>Stands for a protected value that was not saved. Not valid JSON, so no saved value equals it.</summary>
    private const string Withheld = "WITHHELD";
    private readonly string _sessionId;
    private readonly string _dbPath;
    private readonly string _entropy;
    private readonly IKeyMaterialProvider? _keyProvider;
    private readonly string _keyScope;
    private readonly ETL_SQL.Common.ILogger? _logger;
    private SqliteConnection? _connection;

    public SqliteSessionMetadataStore(
        string sessionId,
        string sessionRoot,
        string machineKeyEntropy,
        IKeyMaterialProvider? keyProvider = null,
        string keyScope = "engine-host",
        ETL_SQL.Common.ILogger? logger = null)
    {
        var resolvedRoot = Path.GetFullPath(sessionRoot);
        var candidatePath = Path.Combine(resolvedRoot, sessionId, "metadata.db");
        if (!SafePath.TryResolveWithinRoot(resolvedRoot, candidatePath, out _dbPath))
            throw new ArgumentException("Session metadata path escapes the configured session root.", nameof(sessionId));
        _sessionId = sessionId;
        _entropy = machineKeyEntropy;
        _keyProvider = keyProvider;
        _keyScope = keyScope;
        _logger = logger;
    }

    public async Task InitializeAsync()
    {
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            await Task.Run(() => Directory.CreateDirectory(dir));
        }

        var builder = new SqliteConnectionStringBuilder { DataSource = _dbPath };
        _connection = new SqliteConnection(builder.ConnectionString);
        await _connection.OpenAsync();
        await ClearOlderDeletedValuesAsync();

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = @"
            PRAGMA secure_delete = ON;
            CREATE TABLE IF NOT EXISTS preflight_pins (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                pins TEXT
            );
            CREATE TABLE IF NOT EXISTS variables (
                name TEXT PRIMARY KEY,
                value_json TEXT,
                metadata_json TEXT
            );
            CREATE TABLE IF NOT EXISTS lineage (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                entry_json TEXT
            );
            CREATE TABLE IF NOT EXISTS temp_tables (
                name TEXT PRIMARY KEY,
                schema_json TEXT
            );
            CREATE TABLE IF NOT EXISTS temp_table_chunks (
                table_name TEXT,
                chunk_name TEXT,
                FOREIGN KEY(table_name) REFERENCES temp_tables(name)
            );
            CREATE INDEX IF NOT EXISTS idx_temp_table_chunks_table_name
                ON temp_table_chunks(table_name);
            CREATE TABLE IF NOT EXISTS connections (
                name TEXT PRIMARY KEY,
                info_json TEXT
            );
            CREATE TABLE IF NOT EXISTS docker_state (
                key TEXT PRIMARY KEY,
                value_json TEXT
            );
            CREATE TABLE IF NOT EXISTS tools (
                alias TEXT PRIMARY KEY,
                definition_json TEXT
            );
        ";
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Before 0.24 a deleted value stayed readable in the file's unused space. Rebuilds such a file once; the
    /// version it then carries says that everything deleted since was overwritten.
    /// </summary>
    private async Task ClearOlderDeletedValuesAsync()
    {
        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) >= DeletedValuesOverwritten) return;

        // A session in use elsewhere is not worth a long wait; the next open tries again.
        cmd.CommandTimeout = 2;
        try
        {
            // SQLite rebuilds through a temporary copy, which would otherwise be a file in the system's temp folder.
            cmd.CommandText = $"PRAGMA temp_store = MEMORY; VACUUM; PRAGMA user_version = {DeletedValuesOverwritten};";
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqliteException ex)
        {
            _logger?.Warning(
                "[SESSION] Session {SessionId}: values deleted before 0.24 could not be cleared from its file yet: {Message}",
                _sessionId, ex.Message);
        }
    }

    public async Task SaveVariablesAsync(IDictionary<string, object?> variables, IDictionary<string, VariableMetadata> metadata)
    {
        var rows = new List<object?[]>();
        foreach (var kvp in variables)
        {
            var meta = metadata.TryGetValue(kvp.Key, out var m) ? m : new VariableMetadata();
            var valueJson = JsonSerializer.Serialize(kvp.Value);
            // COMPAT_BREAK: 0.24 — without a key provider a protected value was sealed for the machine user,
            // and an input no script declares was saved in plaintext. Neither is saved now; resume asks again.
            var withhold = _keyProvider is null && meta.ShouldMaskDisplay && kvp.Value is not null;
            rows.Add(new object?[]
            {
                kvp.Key,
                withhold ? Withheld : await ProtectCheckpointAsync(valueJson),
                await ProtectCheckpointAsync(JsonSerializer.Serialize(meta))
            });
        }

        using var transaction = _connection!.BeginTransaction();
        using (var clear = _connection.CreateCommand())
        {
            // A checkpoint holds the variables that exist now; none that an earlier one held stays behind.
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM variables";
            await clear.ExecuteNonQueryAsync();
        }
        await ExecuteBatchedInsertAsync(
            transaction,
            "INSERT OR REPLACE INTO variables (name, value_json, metadata_json) VALUES ",
            rows);
        await transaction.CommitAsync();
    }

    public async Task<(Dictionary<string, object?>, Dictionary<string, VariableMetadata>)> LoadVariablesAsync()
    {
        var variables = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var metadata = new Dictionary<string, VariableMetadata>(StringComparer.OrdinalIgnoreCase);

        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = "SELECT name, value_json, metadata_json FROM variables";
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var name = reader.GetString(0);
            var storedValue = reader.GetString(1);
            if (storedValue == Withheld)
            {
                variables[name] = WithheldValue.Instance;
                metadata[name] = JsonSerializer.Deserialize<VariableMetadata>(
                    await UnprotectCheckpointAsync(reader.GetString(2))) ?? new VariableMetadata();
                continue;
            }
            // Serialized JSON never starts with these prefixes (a string value starts with a quote).
            var valJson = IsMachineProtected(storedValue)
                ? ETL_SQL.Common.CryptoUtils.Unprotect(storedValue, _entropy)
                : await UnprotectCheckpointAsync(storedValue);
            var metaJson = await UnprotectCheckpointAsync(reader.GetString(2));

            var rawValue = JsonSerializer.Deserialize<object?>(valJson);
            variables[name] = UnmarshalJsonValue(rawValue);
            metadata[name] = JsonSerializer.Deserialize<VariableMetadata>(metaJson) ?? new VariableMetadata();
        }

        return (variables, metadata);
    }

    public async Task SavePreflightPinsAsync(PreflightPins? pins)
    {
        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = "DELETE FROM preflight_pins";
        if (pins is not null)
        {
            var json = JsonSerializer.Serialize(pins);
            cmd.CommandText += "; INSERT INTO preflight_pins (id, pins) VALUES (1, @pins)";
            cmd.Parameters.AddWithValue("@pins", _keyProvider is null
                ? ETL_SQL.Common.CryptoUtils.Protect(json, _entropy)
                : await ProtectCheckpointAsync(json));
        }
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<PreflightPins?> LoadPreflightPinsAsync()
    {
        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = "SELECT pins FROM preflight_pins WHERE id = 1";
        if (await cmd.ExecuteScalarAsync() is not string stored) return null;
        try
        {
            // Only the sealed form proves anything: both seals fail when a byte was changed.
            string json;
            if (_keyProvider is not null)
            {
                if (!stored.StartsWith(KeyMaterialEnvelope.Prefix, StringComparison.Ordinal)) return null;
                json = await UnprotectCheckpointAsync(stored);
            }
            else
            {
                if (!IsMachineProtected(stored)) return null;
                json = ETL_SQL.Common.CryptoUtils.Unprotect(stored, _entropy);
            }
            var pins = JsonSerializer.Deserialize<PreflightPins>(json);
            return pins?.SessionId == _sessionId ? pins : null;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException
            or JsonException or ETL_SQL.Core.Common.Exceptions.ExecutionException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private object? UnmarshalJsonValue(object? value)
    {
        if (value is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => element.GetRawText() // Fallback for objects/arrays
            };
        }
        return value;
    }

    public async Task SaveLineageAsync(IEnumerable<LineageEntry> entries)
    {
        using var transaction = _connection!.BeginTransaction();

        using var clearCmd = _connection.CreateCommand();
        clearCmd.Transaction = transaction;
        clearCmd.CommandText = "DELETE FROM lineage";
        await clearCmd.ExecuteNonQueryAsync();

        foreach (var entry in entries)
        {
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT INTO lineage (entry_json) VALUES (@json)";
            cmd.Parameters.AddWithValue("@json", await ProtectCheckpointAsync(JsonSerializer.Serialize(entry.Masked())));
            await cmd.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    public async Task<IEnumerable<LineageEntry>> LoadLineageAsync()
    {
        var result = new List<LineageEntry>();
        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = "SELECT entry_json FROM lineage";
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var entry = JsonSerializer.Deserialize<LineageEntry>(await UnprotectCheckpointAsync(reader.GetString(0)));
            if (entry != null) result.Add(entry);
        }
        return result;
    }

    public async Task SaveTempTablesAsync(IEnumerable<SavedTempTable> tables)
    {
        using var transaction = _connection!.BeginTransaction();
        using (var clear = _connection.CreateCommand())
        {
            // A checkpoint holds the tables that exist now; one dropped since an earlier checkpoint must not come back.
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM temp_table_chunks; DELETE FROM temp_tables";
            await clear.ExecuteNonQueryAsync();
        }
        foreach (var table in tables)
        {
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO temp_tables (name, schema_json) VALUES (@name, @schema)";
            cmd.Parameters.AddWithValue("@name", table.TableName);
            cmd.Parameters.AddWithValue("@schema", await ProtectCheckpointAsync(
                JsonSerializer.Serialize(new SavedDefinition(table.Schema, table.Rules, table.RowCount, table.LastIdentity, table.Indexes, table.CarriedTypes))));
            await cmd.ExecuteNonQueryAsync();

            foreach (var chunk in table.ChunkNames)
            {
                using var chunkCmd = _connection.CreateCommand();
                chunkCmd.Transaction = transaction;
                chunkCmd.CommandText = "INSERT INTO temp_table_chunks (table_name, chunk_name) VALUES (@name, @chunk)";
                chunkCmd.Parameters.AddWithValue("@name", table.TableName);
                chunkCmd.Parameters.AddWithValue("@chunk", await ProtectCheckpointAsync(chunk));
                await chunkCmd.ExecuteNonQueryAsync();
            }
        }
        await transaction.CommitAsync();
    }

    public async Task<IEnumerable<SavedTempTable>> LoadAllTempTablesAsync()
    {
        var tables = new Dictionary<string, TempTableLoadRow>(StringComparer.OrdinalIgnoreCase);

        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = @"
            SELECT t.name, t.schema_json, c.chunk_name
            FROM temp_tables t
            LEFT JOIN temp_table_chunks c ON c.table_name = t.name
            ORDER BY t.name, c.rowid";
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var name = reader.GetString(0);
            if (!tables.TryGetValue(name, out var table))
            {
                // Older versions wrote only the list of columns.
                var json = await UnprotectCheckpointAsync(reader.GetString(1));
                var saved = json.StartsWith('[')
                    ? new SavedDefinition(JsonSerializer.Deserialize<List<ColumnDefinition>>(json) ?? [], null, null, null, null, null)
                    : JsonSerializer.Deserialize<SavedDefinition>(json)!;
                table = new TempTableLoadRow(saved);
                tables[name] = table;
            }

            if (!reader.IsDBNull(2))
                table.ChunkNames.Add(await UnprotectCheckpointAsync(reader.GetString(2)));
        }

        return tables
            .Select(kvp => new SavedTempTable(kvp.Key, kvp.Value.Definition.Columns, kvp.Value.ChunkNames,
                kvp.Value.Definition.Rules, kvp.Value.Definition.RowCount, kvp.Value.Definition.LastIdentity, kvp.Value.Definition.Indexes, kvp.Value.Definition.CarriedTypes))
            .ToList();
    }

    public async Task SaveConnectionsAsync(IEnumerable<ETL_SQL.Core.Data.ConnectionInfo> connections)
    {
        var rows = new List<object?[]>();
        foreach (var conn in connections)
        {
            // COMPAT_BREAK: 0.24 — a connection with a credential was sealed for the machine user. Without a key
            // provider only what a resumed run needs to make it again is saved.
            var json = JsonSerializer.Serialize(_keyProvider is null ? WithoutCredential(conn) : conn);
            var protectedJson = _keyProvider is null
                ? ETL_SQL.Common.CryptoUtils.Protect(json, _entropy)
                : await ProtectCheckpointAsync(json);
            rows.Add(new object?[]
            {
                conn.Name,
                protectedJson
            });
        }

        using var transaction = _connection!.BeginTransaction();

        using var clearCmd = _connection.CreateCommand();
        clearCmd.Transaction = transaction;
        clearCmd.CommandText = "DELETE FROM connections";
        await clearCmd.ExecuteNonQueryAsync();

        await ExecuteBatchedInsertAsync(
            transaction,
            "INSERT INTO connections (name, info_json) VALUES ",
            rows);
        await transaction.CommitAsync();
    }

    /// <summary>The connection, or only its name and how to make it again when it holds a credential.</summary>
    private static ETL_SQL.Core.Data.ConnectionInfo WithoutCredential(ETL_SQL.Core.Data.ConnectionInfo conn) =>
        !conn.HoldsProtectedValue && !ETL_SQL.Core.Data.ProtectionBoundary.HoldsCredential(conn.ConnectionString, conn.Options)
            ? conn
            : new ETL_SQL.Core.Data.ConnectionInfo
            {
                Name = conn.Name,
                Type = conn.Type,
                Withheld = true,
                BuiltBy = conn.BuiltBy,
                PublicSettings = conn.PublicSettings
            };

    /// <summary>
    /// A credential is used only when the key provider sealed it. One that an earlier version sealed for the machine
    /// user is not.
    /// </summary>
    public async Task<IEnumerable<ETL_SQL.Core.Data.ConnectionInfo>> LoadConnectionsAsync()
    {
        var result = new List<ETL_SQL.Core.Data.ConnectionInfo>();
        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = "SELECT info_json FROM connections";
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var protectedJson = reader.GetString(0);
            var sealedByProvider = protectedJson.StartsWith(KeyMaterialEnvelope.Prefix, StringComparison.Ordinal);
            var json = sealedByProvider
                ? await UnprotectCheckpointAsync(protectedJson)
                : ETL_SQL.Common.CryptoUtils.Unprotect(protectedJson, _entropy);
            var info = JsonSerializer.Deserialize<ETL_SQL.Core.Data.ConnectionInfo>(json);
            if (info != null)
            {
                result.Add(sealedByProvider ? info : WithoutCredential(info));
            }
        }
        return result;
    }



    public async Task SaveDockerStateAsync(string? lastConn, IDictionary<string, string>? connStrings)
    {
        // COMPAT_BREAK: 0.24 — the last connection string, with its password, was saved in plaintext and the others
        // sealed for the machine user. Without a key provider an empty string marks each one that was not saved.
        if (_keyProvider is null)
        {
            lastConn = lastConn is null ? null : "";
            connStrings = connStrings?.ToDictionary(c => c.Key, _ => "", StringComparer.OrdinalIgnoreCase);
        }

        using var transaction = _connection!.BeginTransaction();

        using var cmd1 = _connection.CreateCommand();
        cmd1.Transaction = transaction;
        cmd1.CommandText = "INSERT OR REPLACE INTO docker_state (key, value_json) VALUES ('last_conn', @val)";
        var lastJson = JsonSerializer.Serialize(lastConn);
        cmd1.Parameters.AddWithValue("@val", _keyProvider is null
            ? lastJson
            : await ProtectCheckpointAsync(lastJson));
        await cmd1.ExecuteNonQueryAsync();

        using var cmd2 = _connection.CreateCommand();
        cmd2.Transaction = transaction;
        cmd2.CommandText = "INSERT OR REPLACE INTO docker_state (key, value_json) VALUES ('conn_strings', @val)";

        var connJson = JsonSerializer.Serialize(connStrings);
        var protectedConnJson = _keyProvider is null
            ? ETL_SQL.Common.CryptoUtils.Protect(connJson, _entropy)
            : await ProtectCheckpointAsync(connJson);
        cmd2.Parameters.AddWithValue("@val", protectedConnJson);
        await cmd2.ExecuteNonQueryAsync();

        await transaction.CommitAsync();
    }

    public async Task<(string? LastConn, Dictionary<string, string> ConnStrings)> LoadDockerStateAsync()
    {
        string? lastConn = null;
        var connStrings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = "SELECT key, value_json FROM docker_state";
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var key = reader.GetString(0);
            var val = reader.GetString(1);
            var sealedByProvider = val.StartsWith(KeyMaterialEnvelope.Prefix, StringComparison.Ordinal);
            if (key == "last_conn")
            {
                lastConn = JsonSerializer.Deserialize<string?>(await UnprotectCheckpointAsync(val));
                if (!sealedByProvider && lastConn is not null) lastConn = "";
            }
            else if (key == "conn_strings")
            {
                var unprotectedJson = sealedByProvider
                    ? await UnprotectCheckpointAsync(val)
                    : ETL_SQL.Common.CryptoUtils.Unprotect(val, _entropy);
                connStrings = JsonSerializer.Deserialize<Dictionary<string, string>>(unprotectedJson) ?? new();
                if (!sealedByProvider)
                    foreach (var name in connStrings.Keys.ToList()) connStrings[name] = "";
            }
        }

        return (lastConn, connStrings);
    }

    private static bool IsMachineProtected(string value) =>
        value.StartsWith("DPAPI:", StringComparison.Ordinal)
        || value.StartsWith("DPAPI-M:", StringComparison.Ordinal)
        || value.StartsWith("MACHINE:", StringComparison.Ordinal);

    private Task<string> ProtectCheckpointAsync(string value) => _keyProvider is null
        ? Task.FromResult(value)
        : KeyMaterialEnvelope.ProtectAsync(
            value, _keyProvider, new KeyMaterialRequest(_keyScope, KeyPurpose.Checkpoint));

    private Task<string> UnprotectCheckpointAsync(string value) =>
        value.StartsWith(KeyMaterialEnvelope.Prefix, StringComparison.Ordinal)
            ? _keyProvider is null
                ? throw new InvalidOperationException(
                    "Checkpoint metadata requires the configured key-material provider.")
                : KeyMaterialEnvelope.UnprotectAsync(
                    value, _keyProvider, _keyScope, KeyPurpose.Checkpoint)
            : Task.FromResult(value);

    public void Dispose()
    {
        if (_connection != null)
        {
            // ClearPool releases the file handle from the connection pool so that
            // the caller can delete the session directory immediately after disposal.
            SqliteConnection.ClearPool(_connection);
            _connection.Dispose();
            _connection = null;
        }
    }

    private sealed record SavedDefinition(List<ColumnDefinition> Columns, string? Rules, long? RowCount, long? LastIdentity, List<SavedIndex>? Indexes,
        Dictionary<string, string>? CarriedTypes);

    private sealed record TempTableLoadRow(SavedDefinition Definition)
    {
        public List<string> ChunkNames { get; } = [];
    }

    private async Task ExecuteBatchedInsertAsync(
        SqliteTransaction transaction,
        string insertPrefix,
        IReadOnlyList<object?[]> rows)
    {
        if (rows.Count == 0)
            return;

        var valuesPerRow = rows[0].Length;
        var rowsPerBatch = Math.Max(1, MaxSqliteParametersPerCommand / valuesPerRow);

        for (var offset = 0; offset < rows.Count; offset += rowsPerBatch)
        {
            var batchSize = Math.Min(rowsPerBatch, rows.Count - offset);
            using var cmd = _connection!.CreateCommand();
            cmd.Transaction = transaction;

            var valueClauses = new List<string>(capacity: batchSize);
            for (var rowIndex = 0; rowIndex < batchSize; rowIndex++)
            {
                var parameterNames = new List<string>(capacity: valuesPerRow);
                var row = rows[offset + rowIndex];
                for (var valueIndex = 0; valueIndex < valuesPerRow; valueIndex++)
                {
                    var parameterName = $"@p{rowIndex}_{valueIndex}";
                    parameterNames.Add(parameterName);
                    cmd.Parameters.AddWithValue(parameterName, row[valueIndex] ?? DBNull.Value);
                }

                valueClauses.Add($"({string.Join(", ", parameterNames)})");
            }

            cmd.CommandText = insertPrefix + string.Join(", ", valueClauses);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}

public sealed class SqliteSessionMetadataStoreFactory(
    IKeyMaterialProvider? keyProvider = null,
    KeyMaterialHostScope? hostScope = null,
    ETL_SQL.Common.ILogger? logger = null) : ISessionMetadataStoreFactory
{
    public ISessionMetadataStore Create(
        string sessionId,
        string sessionRoot,
        string machineKeyEntropy,
        string? keyScope = null)
    {
        if (hostScope?.RequireExplicitScope == true && string.IsNullOrWhiteSpace(keyScope))
            throw new UnauthorizedAccessException(
                "Shared checkpoint persistence requires an explicit server-derived tenant scope.");
        var resolvedScope = string.IsNullOrWhiteSpace(keyScope)
            ? hostScope?.Value ?? "engine-host"
            : ETL_SQL.Core.Multitenancy.TenantId.FromTrustedSource(keyScope).Value;
        return new SqliteSessionMetadataStore(
            sessionId,
            sessionRoot,
            machineKeyEntropy,
            keyProvider,
            resolvedScope,
            logger);
    }
}
