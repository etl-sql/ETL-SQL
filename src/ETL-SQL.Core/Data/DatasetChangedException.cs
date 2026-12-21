using System;

namespace ETL_SQL.Core.Data;

/// <summary>
/// A dataset write was refused because the dataset was refreshed, edited, deleted or created by
/// something else after this write began. Nothing was stored, and running the statement again is safe.
/// </summary>
public sealed class DatasetChangedException(string datasetName, Exception? innerException = null)
    : InvalidOperationException(
        $"Dataset '{datasetName}' was changed by something else while this statement was running. " +
        "The newer version was kept; run it again.",
        innerException);
