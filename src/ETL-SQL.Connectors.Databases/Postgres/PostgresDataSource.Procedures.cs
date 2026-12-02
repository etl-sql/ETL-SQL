using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Npgsql;
using NpgsqlTypes;

namespace ETL_SQL.Connectors.Postgres
{
    public partial class PostgresDataSource : IStoredProcedureSource
    {
        [GeneratedRegex(@"^[A-Za-z_][\w$]*$")]
        private static partial Regex ArgumentNamePattern();

        /// <summary>
        /// Calls a procedure with <c>CALL</c>, or a function with <c>SELECT * FROM</c>, so a
        /// set-returning function's rows can be loaded with INTO. Named arguments use PostgreSQL's
        /// <c>name =&gt; value</c> notation. A procedure returns its INOUT and OUT parameters as one
        /// row; OUTPUT arguments are read from that row by name, or in order when positional.
        /// </summary>
        public async Task<ProcedureCallResult> ExecuteProcedureAsync(
            string procedureName, IReadOnlyList<ProcedureArgument> arguments, CancellationToken cancellationToken)
        {
            StoredProcedureCall.ValidateName(procedureName);
            var list = new List<string>();
            for (int i = 0; i < arguments.Count; i++)
            {
                var name = arguments[i].Name is { } n ? StoredProcedureCall.BareName(n) : null;
                if (name is not null && !ArgumentNamePattern().IsMatch(name))
                    throw new ExecutionException($"'{arguments[i].Name}' is not a valid parameter name.");
                list.Add(name is null ? $"@p{i}" : $"{name} => @p{i}");
            }

            bool isFunction = await IsFunctionAsync(procedureName, cancellationToken);
            var sql = isFunction
                ? $"SELECT * FROM {procedureName}({string.Join(", ", list)})"
                : $"CALL {procedureName}({string.Join(", ", list)})";

            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                await using var cmd = CreateCommand(sql, conn);
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;
                for (int i = 0; i < arguments.Count; i++)
                    cmd.Parameters.Add(UntypedParameter($"p{i}", arguments[i].Value));
                var resultSets = await StoredProcedureCall.ReadResultSetsAsync(cmd, effectiveCancellationToken);
                return new ProcedureCallResult(resultSets, ReadOutputs(procedureName, arguments, resultSets));
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        /// <summary>
        /// A value sent as an untyped literal, as if written <c>'5'</c> in the call: PostgreSQL then
        /// picks the procedure and converts the value by the declared parameter type. ETL-SQL numbers
        /// are decimals, and numeric does not convert implicitly to integer, so a typed value would
        /// match no <c>integer</c> parameter. Binary values keep their type.
        /// </summary>
        private static NpgsqlParameter UntypedParameter(string name, object? value)
        {
            if (value is byte[] bytes) return new NpgsqlParameter(name, bytes);
            string? text = value switch
            {
                null or DBNull => null,
                bool b => b ? "true" : "false",
                DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
                DateTimeOffset d => d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TimeOnly t => t.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString()
            };
            return new NpgsqlParameter(name, NpgsqlDbType.Unknown) { Value = (object?)text ?? DBNull.Value };
        }

        private static Dictionary<int, object?> ReadOutputs(
            string procedureName, IReadOnlyList<ProcedureArgument> arguments, List<DataTable> resultSets)
        {
            var outputs = new Dictionary<int, object?>();
            if (!arguments.Any(a => a.IsOutput)) return outputs;

            var table = resultSets.FirstOrDefault();
            var row = table?.Rows.FirstOrDefault();
            if (table is null || row is null)
                throw new ExecutionException($"{procedureName} returned no OUT or INOUT values for its OUTPUT arguments.");

            var named = arguments.Where(a => a.IsOutput && a.Name is not null)
                .Select(a => StoredProcedureCall.BareName(a.Name!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unnamed = new Queue<string>(table.ColumnNames.Where(c => !named.Contains(c)));
            for (int i = 0; i < arguments.Count; i++)
            {
                if (!arguments[i].IsOutput) continue;
                var column = arguments[i].Name is { } n
                    ? table.ColumnNames.FirstOrDefault(c => string.Equals(c, StoredProcedureCall.BareName(n), StringComparison.OrdinalIgnoreCase))
                    : unnamed.Count > 0 ? unnamed.Dequeue() : null;
                if (column is null)
                    throw new ExecutionException($"{procedureName} returned no value for OUTPUT argument {i + 1}; is it INOUT or OUT?");
                outputs[i] = row[column];
            }
            return outputs;
        }

        /// <summary>True when the name resolves only to functions, which CALL cannot run.</summary>
        private async Task<bool> IsFunctionAsync(string procedureName, CancellationToken cancellationToken)
        {
            var parts = procedureName.Split('.');
            static string Unquote(string part) =>
                part.StartsWith('"') ? part[1..^1] : part.ToLowerInvariant();
            var name = Unquote(parts[^1]);
            string sql;
            List<object?> values;
            if (parts.Length > 1)
            {
                sql = "SELECT DISTINCT p.prokind::text AS kind FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE p.proname = @p0 AND n.nspname = @p1";
                values = [name, Unquote(parts[^2])];
            }
            else
            {
                sql = "SELECT DISTINCT p.prokind::text AS kind FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE p.proname = @p0 AND n.nspname = ANY (current_schemas(true))";
                values = [name];
            }

            var kinds = new HashSet<string>();
            await foreach (var batch in ExecuteRawSql(sql, values, cancellationToken))
            {
                foreach (var row in batch.Rows)
                    if (row["kind"] is string kind) kinds.Add(kind);
            }
            return kinds.Contains("f") && !kinds.Contains("p");
        }
    }
}
