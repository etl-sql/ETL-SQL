using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Engine;

/// <summary>
/// A value sealed with a script password was reached where no script password can be supplied
/// (an Orchestrator worker). The message says what to do instead and never names the value.
/// </summary>
public sealed class ScriptPasswordUnavailableException(string message) : ExecutionException(message);
