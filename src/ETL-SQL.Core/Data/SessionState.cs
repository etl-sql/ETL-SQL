using System;
using System.Collections.Generic;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Data;

public class SessionState
{
    public string SessionId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime LastModifiedAt { get; set; }

    // Variables
    public Dictionary<string, object?> GlobalVariables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, VariableMetadata> GlobalMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Protected variables whose values were not saved, because no key provider could seal them.</summary>
    public List<string> WithheldVariables { get; set; } = new();

    /// <summary>The scripts the interrupted run checked; null when the session does not prove them.</summary>
    public ETL_SQL.Core.Execution.PreflightPins? PreflightPins { get; set; }

    // Connections
    public List<ConnectionInfo> Connections { get; set; } = new();

    // Tool Definitions


    // Docker State
    public string? LastDockerConnectionString { get; set; }
    public Dictionary<string, string> DockerConnectionStrings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Temp Tables
    public List<TempTableInfo> TempTables { get; set; } = new();

    // Lineage
    public List<LineageEntry> LineageEntries { get; set; } = new();

    // Script context for recovery
    public string? LastScriptSource { get; set; }

    // Auditing
    public string? OwnerUser { get; set; }
    public string? OwnerMachine { get; set; }
}

public class ConnectionInfo
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string ConnectionString { get; set; } = string.Empty;
    public Dictionary<string, string> Options { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the connection was built from a protected value that its option names don't show.</summary>
    public bool HoldsProtectedValue { get; set; }

    /// <summary>True when the target and options were not saved, because no key provider could seal them.</summary>
    public bool Withheld { get; set; }

    /// <summary>
    /// The top-level statements, by position, that built the connection. Null when others took part, or when one
    /// ran twice: then running them again would not give the same connection.
    /// </summary>
    public List<int>? BuiltBy { get; set; }

    /// <summary>A keyed digest of the public settings. It shows whether a connection made again has the same ones.</summary>
    public string? PublicSettings { get; set; }

    /// <summary>True when a <c>SHARED:</c> entry supplied the connection. The resumed run can't change it either.</summary>
    public bool IsShared { get; set; }

    /// <summary>The name that lineage shows for the connection. No connector has it in its options.</summary>
    public string? LineageName { get; set; }
}

public class TempTableInfo
{
    public string Name { get; set; } = string.Empty;
    public List<string> SpillChunkNames { get; set; } = new();
    public List<ColumnDefinition> Columns { get; set; } = new();
    /// <summary>See <see cref="ETL_SQL.Core.Execution.SavedTempTable"/>.</summary>
    public string? Rules { get; set; }
    /// <summary>Null in a session that an older version saved.</summary>
    public long? RowCount { get; set; }
    public long? LastIdentity { get; set; }
    public Dictionary<string, string>? CarriedTypes { get; set; }
    public List<ETL_SQL.Core.Execution.SavedIndex> Indexes { get; set; } = new();
}
