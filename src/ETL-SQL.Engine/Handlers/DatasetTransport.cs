using ETL_SQL.Core;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// Shared transport KEYFILE authorization for EXPORT DATASET and PUBLISH DATASET.
/// </summary>
internal static class DatasetTransport
{
    /// <summary>
    /// Resolves the script-supplied KEYFILE through the same path policy as any other file read,
    /// so a transport key cannot be taken from a system directory or outside the approved roots.
    /// </summary>
    internal static string AuthorizeKeyFile(IExecutionContext context, string keyFile) =>
        new FileSystemPolicyAuthorizer(context.SecurityService)
            .Authorize(context, context.ResolvePath(keyFile), FileSystemAccessKind.Read, validateFileType: false)
            .CanonicalPath;
}
