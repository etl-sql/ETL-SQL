using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using DataTable = ETL_SQL.Data.DataTable;

namespace ETL_SQL.Connectors.Shared
{
    /// <summary>
    /// Calls a stored procedure through ADO.NET: the provider reads the procedure's declared
    /// parameters, the call's named and positional arguments are matched to them, and the
    /// procedure runs as <see cref="CommandType.StoredProcedure"/>, so values are always bound
    /// and OUTPUT values come back with the procedure's own types.
    /// </summary>
    internal static partial class StoredProcedureCall
    {
        // One name part: a plain identifier or a [bracketed], "double-quoted" or `backtick` one.
        [GeneratedRegex("""^(?:[A-Za-z_#][\w$#]*|\[[^\]]+\]|"[^"]+"|`[^`]+`)(?:\.(?:[A-Za-z_#][\w$#]*|\[[^\]]+\]|"[^"]+"|`[^`]+`))*$""")]
        private static partial Regex ProcedureNamePattern();

        /// <summary>Refuses a procedure name that is not a dotted identifier, before it reaches SQL text.</summary>
        public static void ValidateName(string procedureName)
        {
            if (!ProcedureNamePattern().IsMatch(procedureName))
                throw new ExecutionException($"'{procedureName}' is not a valid procedure name.");
        }

        public static string BareName(string parameterName) => parameterName.TrimStart('@', ':', '?');

        /// <summary>
        /// Runs <paramref name="command"/>, whose connection, transaction and procedure name are set,
        /// after <paramref name="deriveParameters"/> has filled in the declared parameters.
        /// </summary>
        public static async Task<ProcedureCallResult> RunAsync(
            DbCommand command,
            Action<DbCommand> deriveParameters,
            IReadOnlyList<ProcedureArgument> arguments,
            Func<object?, object?> toProviderValue,
            CancellationToken cancellationToken)
        {
            command.CommandType = CommandType.StoredProcedure;
            deriveParameters(command);

            var bound = Bind(command, arguments, toProviderValue);

            var resultSets = await ReadResultSetsAsync(command, cancellationToken);

            // OUTPUT values are only final once the reader is closed.
            var outputs = new Dictionary<int, object?>();
            foreach (var (argument, parameter) in bound)
            {
                if (arguments[argument].IsOutput)
                    outputs[argument] = parameter.Value is DBNull ? null : parameter.Value;
            }
            return new ProcedureCallResult(resultSets, outputs);
        }

        /// <summary>Every rowset the command returns, in order; statements without columns are skipped.</summary>
        public static async Task<List<DataTable>> ReadResultSetsAsync(DbCommand command, CancellationToken cancellationToken)
        {
            var resultSets = new List<DataTable>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            do
            {
                if (reader.FieldCount == 0) continue;
                var table = new DataTable { ResultSetIndex = resultSets.Count };
                table.SetColumns(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList());
                while (await reader.ReadAsync(cancellationToken))
                {
                    var row = table.NewRow();
                    for (int i = 0; i < reader.FieldCount; i++)
                        row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    await table.AddRowAsync(row);
                }
                resultSets.Add(table);
            } while (await reader.NextResultAsync(cancellationToken));
            return resultSets;
        }

        /// <summary>
        /// Matches arguments to the declared parameters: positional ones in order, named ones by
        /// name (with or without @). Declared parameters the call leaves out are dropped so the
        /// procedure's defaults apply. Returns each argument's position with its parameter.
        /// </summary>
        private static List<(int Argument, DbParameter Parameter)> Bind(
            DbCommand command, IReadOnlyList<ProcedureArgument> arguments, Func<object?, object?> toProviderValue)
        {
            var declared = command.Parameters.Cast<DbParameter>()
                .Where(p => p.Direction != ParameterDirection.ReturnValue)
                .ToList();
            var bound = new List<(int, DbParameter)>();
            var used = new HashSet<DbParameter>();
            int next = 0;

            for (int i = 0; i < arguments.Count; i++)
            {
                var argument = arguments[i];
                DbParameter? parameter;
                if (argument.Name is null)
                {
                    if (bound.Any(b => arguments[b.Item1].Name is not null))
                        throw new ExecutionException($"Positional argument {i + 1} of {command.CommandText} follows a named one; put positional arguments first.");
                    if (next >= declared.Count)
                        throw new ExecutionException($"{command.CommandText} takes {declared.Count} parameter(s); the call passes more.");
                    parameter = declared[next++];
                }
                else
                {
                    var name = BareName(argument.Name);
                    parameter = declared.FirstOrDefault(p => string.Equals(BareName(p.ParameterName), name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ExecutionException($"{command.CommandText} has no parameter @{name}.");
                }

                if (!used.Add(parameter))
                    throw new ExecutionException($"Parameter {parameter.ParameterName} of {command.CommandText} is passed twice.");
                if (argument.IsOutput && parameter.Direction == ParameterDirection.Input)
                    throw new ExecutionException($"Parameter {parameter.ParameterName} of {command.CommandText} is not an OUTPUT parameter.");

                parameter.Value = parameter.Direction == ParameterDirection.Output
                    ? DBNull.Value
                    : toProviderValue(argument.Value) ?? DBNull.Value;
                bound.Add((i, parameter));
            }

            foreach (var parameter in declared.Where(p => !used.Contains(p)))
                command.Parameters.Remove(parameter);
            return bound;
        }
    }
}
