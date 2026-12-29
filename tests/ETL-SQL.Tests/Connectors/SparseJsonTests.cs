using System.Text;
using System.Text.Json;
using ETL_SQL.Core.Common;

namespace ETL_SQL.Tests.Connectors;

public sealed class SparseJsonTests
{
    private const string Feed = """
        {"data":{"visits":[{"id":1,"meta":{"name":"West"}},{"id":2,"items":[1,2]},{"id":3}]}}
        """;

    [Fact]
    public void DiscoveryIncludesLaterProperties()
    {
        using var document = JsonDocument.Parse(Feed);
        Assert.Equal(["id", "meta", "items"], JsonExtractor.GetColumns(document, "$.data.visits"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingFieldsAreNullAcrossRowsAndBatches(bool streaming)
    {
        using var document = JsonDocument.Parse(Feed);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Feed));
        var batches = await (streaming
            ? JsonExtractor.ExtractBatchesAsync(stream, "$.data.visits", 2)
            : JsonExtractor.ExtractBatches(document, "$.data.visits", 2)).ToListAsync();
        Assert.Equal(2, batches.Count);
        var rows = batches.SelectMany(batch => batch.Rows).ToList();
        Assert.All(rows, row => Assert.Equal(["id", "meta", "items"], row.GetColumnNames()));
        Assert.Null(rows[0]["items"]);
        Assert.NotNull(rows[0]["meta"]);
        Assert.Null(rows[1]["meta"]);
        Assert.NotNull(rows[1]["items"]);
        Assert.Null(rows[2]["meta"]);
        Assert.Null(rows[2]["items"]);
    }
}
