namespace ETL_SQL.Tests.Engine;

/// <summary>A SELECT that fails after it read the first rows closes its source. The file stayed open.</summary>
public sealed class FailedSelectClosesItsSourceTests : IDisposable
{
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "failed-select-" + Guid.NewGuid().ToString("N"));

    public FailedSelectClosesItsSourceTests() => Directory.CreateDirectory(_folder);

    [Theory]
    [InlineData("SELECT id, name EXPECT NOT NULL ON FAILURE QUARANTINE FROM f")]
    [InlineData("SELECT id, name EXPECT NOT NULL ON FAILURE QUARANTINE INTO #t FROM f")]
    [InlineData("SELECT id, name EXPECT NOT NULL ON FAILURE QUARANTINE FROM f ORDER BY id")]
    [InlineData("SELECT id, name EXPECT NOT NULL ON FAILURE QUARANTINE FROM f LIMIT @none")]
    public async Task TheFileIsNotLocked(string select)
    {
        var path = Path.Combine(_folder, "in.csv");
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 20000).Select(i => $"{i},name{i}").Prepend("id,name"));

        await QueryResultText.RunAsync($"CREATE CONNECTION f AS FLATFILE('{path}', HEADER = ON); DECLARE @none INT; DECLARE @failed INT = 0; "
            + $"BEGIN TRY {select}; END TRY BEGIN CATCH SET @failed = 1; END CATCH; "
            + "IF @failed = 0 THROW 50001, 'the query did not fail', 1; SELECT 1 AS done;");

        await using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
