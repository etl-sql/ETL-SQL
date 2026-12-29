using System.Collections.Generic;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Engine.Jobs;

/// <summary>
/// The bundle reads a hosted worker can ask its parent for. Every one is of the run's own tenant, which the parent knows
/// and the request cannot name. There is no request that publishes.
/// </summary>
public static class BundleServiceContract
{
    /// <summary>The newest version of a bundle. The answer stays the same for the whole run.</summary>
    public const string Latest = "bundle.latest";
    public const string Version = "bundle.version";
    public const string List = "bundle.list";
    public const string Versions = "bundle.versions";
    public const string Files = "bundle.files";
    public const string File = "bundle.file";
    public const string Dependencies = "bundle.dependencies";

    public const string RequestInvalid = "BUNDLE_REQUEST_INVALID";
    public const string FileTooLarge = "BUNDLE_FILE_TOO_LARGE";

    /// <summary>The largest file a worker can read, in UTF-8 bytes.</summary>
    public const int MaximumFileBytes = 16 * 1024 * 1024;

    /// <summary>The most file content in one answer. As base64 it leaves room for the rest of the frame.</summary>
    public const int PieceBytes = 512 * 1024;

    /// <summary>The most rows in one answer.</summary>
    public const int PageRows = 200;
}

public sealed record BundleNameRequest(string Bundle);

public sealed record BundleVersionRequest(string Bundle, int Version);

/// <param name="Bundle">Null only in a list of bundles.</param>
/// <param name="Version">Null where every version is meant.</param>
/// <param name="Skip">How many rows the caller already has.</param>
public sealed record BundlePageRequest(string? Bundle, int? Version, int Skip);

public sealed record BundleFileRequest(string Bundle, int Version, string Path, int Offset);

/// <summary>A bundle version, or null when the run's tenant has none.</summary>
public sealed record BundleVersionAnswer(BundleVersionInfo? Found);

/// <param name="Info">The file without its content.</param>
/// <param name="Length">The size of the whole content in UTF-8 bytes.</param>
/// <param name="Sha256">The digest of the whole content, which the reader checks once it has every piece.</param>
/// <param name="Piece">Content from the offset that was asked for.</param>
public sealed record BundleFilePiece(BundleFileInfo Info, int Length, string Sha256, byte[] Piece);

/// <summary>A file, or null when the run's tenant has none.</summary>
public sealed record BundleFileAnswer(BundleFilePiece? Found);
