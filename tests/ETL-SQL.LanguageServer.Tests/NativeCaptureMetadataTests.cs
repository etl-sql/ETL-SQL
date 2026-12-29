using System.Threading.Tasks;
using ETL_SQL.Core.Services;
using ETL_SQL.LSP;
using Microsoft.Extensions.Logging.Abstractions;
using OmniSharp.Extensions.LanguageServer.Protocol;
using Xunit;

namespace ETL_SQL.LanguageServer.Tests;

public class NativeCaptureMetadataTests
{
    [Fact]
    public async Task OnlyRetainedSlotsAreRegistered()
    {
        var uri = DocumentUri.From("untitled:multi-capture.etlsql");
        var metadata = new MetadataManager(ETL_SQL.Common.NullLogger.Instance, new ETL_SQL.Data.ConnectorRegistry())
        {
            SchemaCacheDirectory = null,
            DisableBackgroundRefresh = true
        };
        var handler = new TextDocumentHandler(NullLoggerFactory.Instance, metadata, new DocumentStateStore());
        await handler.FastAnalyzeAsync(uri, "EXECUTE db INTO #a, _, #b BEGIN SELECT 1; SELECT 2; SELECT 3; END;");
        var names = await metadata.GetTempTablesAsync(uri.ToString());
        Assert.Contains("#a", names);
        Assert.Contains("#b", names);
        Assert.DoesNotContain("_", names);
    }
}
