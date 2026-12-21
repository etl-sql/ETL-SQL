using ETL_SQL.Connectors.BigQuery;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using Google.Apis.Bigquery.v2.Data;
using Google.Cloud.BigQuery.V2;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// NT05: a shortened BigQuery timeout sets server-side JobTimeoutMs and cancels the job when waiting
/// for results times out or is cancelled, so the job does not keep running and billing.
/// </summary>
[Trait("Connector", "BIGQUERY")]
[Trait("CertificationClass", "MetadataOnly")]
public sealed class BigQueryJobTimeoutTests
{
    private static BigQueryDataSource CreateDataSource(
        Mock<BigQueryClient> clientMock,
        Dictionary<string, string>? extraOptions = null)
    {
        var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PROJECT_ID"] = "p",
            ["DATASET"] = "d",
        };
        if (extraOptions != null)
        {
            foreach (var (k, v) in extraOptions) opts[k] = v;
        }

        return new BigQueryDataSource(
            SystemExecutionContext.Instance,
            "project=p;dataset=d;",
            null,
            opts,
            clientMock.Object);
    }

    private static BigQueryJob MakeJob(Mock<BigQueryClient> mock, string jobId) =>
        new(mock.Object, new Job
        {
            JobReference = new JobReference { ProjectId = "p", JobId = jobId, Location = "US" },
            Status = new JobStatus { State = "RUNNING" },
        });

    private static BigQueryResults MakeResults(Mock<BigQueryClient> mock, string jobId, bool completed) =>
        new(mock.Object, new GetQueryResultsResponse
        {
            JobComplete = completed,
            JobReference = new JobReference { ProjectId = "p", JobId = jobId, Location = "US" },
            Rows = new List<TableRow>(),
            TotalRows = 0,
        }, null, new GetQueryResultsOptions());

    [Fact]
    public async Task ShortenedPerBlockTimeout_SetsJobTimeoutMsAndResultsTimeout()
    {
        var mock = new Mock<BigQueryClient>();
        QueryOptions? capturedQueryOptions = null;
        GetQueryResultsOptions? capturedResultsOptions = null;

        mock.Setup(c => c.CreateQueryJobAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<BigQueryParameter>>(),
                It.IsAny<QueryOptions>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IEnumerable<BigQueryParameter> _, QueryOptions opts, CancellationToken _) =>
            {
                capturedQueryOptions = opts;
                return Task.FromResult(MakeJob(mock, opts.JobId!));
            });

        mock.Setup(c => c.GetQueryResultsAsync(
                It.IsAny<JobReference>(), It.IsAny<GetQueryResultsOptions>(), It.IsAny<CancellationToken>()))
            .Returns((JobReference reference, GetQueryResultsOptions opts, CancellationToken _) =>
            {
                capturedResultsOptions = opts;
                return Task.FromResult(MakeResults(mock, reference.JobId, completed: true));
            });

        var ds = CreateDataSource(mock, new Dictionary<string, string> { ["TIMEOUT_SECONDS"] = "600" });

        await ds.ExecuteRawSql(
                "SELECT 1",
                parameters: null,
                options: new RawSqlExecutionOptions(TimeoutSeconds: 7))
            .ToListAsync();

        Assert.NotNull(capturedQueryOptions);
        Assert.NotNull(capturedQueryOptions!.JobConfigurationModifier);
        var cfg = new JobConfiguration();
        capturedQueryOptions.JobConfigurationModifier!(cfg);
        Assert.Equal(7_000L, cfg.JobTimeoutMs);

        Assert.NotNull(capturedResultsOptions);
        Assert.Equal(TimeSpan.FromSeconds(7), capturedResultsOptions!.Timeout);

        mock.Verify(
            c => c.CancelJobAsync(It.IsAny<JobReference>(), It.IsAny<CancelJobOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ConnectionTimeout_AlsoSetsJobTimeoutMsWhenNoBlockOverride()
    {
        var mock = new Mock<BigQueryClient>();
        QueryOptions? capturedQueryOptions = null;

        mock.Setup(c => c.CreateQueryJobAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<BigQueryParameter>>(),
                It.IsAny<QueryOptions>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IEnumerable<BigQueryParameter> _, QueryOptions opts, CancellationToken _) =>
            {
                capturedQueryOptions = opts;
                return Task.FromResult(MakeJob(mock, opts.JobId!));
            });

        mock.Setup(c => c.GetQueryResultsAsync(
                It.IsAny<JobReference>(), It.IsAny<GetQueryResultsOptions>(), It.IsAny<CancellationToken>()))
            .Returns((JobReference reference, GetQueryResultsOptions _, CancellationToken _) =>
                Task.FromResult(MakeResults(mock, reference.JobId, completed: true)));

        var ds = CreateDataSource(mock, new Dictionary<string, string> { ["TIMEOUT_SECONDS"] = "45" });

        await ds.ExecuteRawSql("SELECT 1").ToListAsync();

        var cfg = new JobConfiguration();
        capturedQueryOptions!.JobConfigurationModifier!(cfg);
        Assert.Equal(45_000L, cfg.JobTimeoutMs);
    }

    [Fact]
    public async Task ResultsWaitTimeoutException_CancelsJobOnceAndDoesNotRetryWait()
    {
        var mock = new Mock<BigQueryClient>();
        string? createdJobId = null;
        JobReference? cancelledRef = null;

        mock.Setup(c => c.CreateQueryJobAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<BigQueryParameter>>(),
                It.IsAny<QueryOptions>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IEnumerable<BigQueryParameter> _, QueryOptions opts, CancellationToken _) =>
            {
                createdJobId = opts.JobId;
                return Task.FromResult(MakeJob(mock, opts.JobId!));
            });

        mock.Setup(c => c.GetQueryResultsAsync(
                It.IsAny<JobReference>(), It.IsAny<GetQueryResultsOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("wait expired"));

        mock.Setup(c => c.CancelJobAsync(
                It.IsAny<JobReference>(), It.IsAny<CancelJobOptions>(), It.IsAny<CancellationToken>()))
            .Returns((JobReference reference, CancelJobOptions _, CancellationToken _) =>
            {
                cancelledRef = reference;
                return Task.FromResult(MakeJob(mock, reference.JobId));
            });

        var ds = CreateDataSource(mock);

        var ex = await Assert.ThrowsAsync<ExecutionException>(() =>
            ds.ExecuteRawSql("SELECT 1", null, new RawSqlExecutionOptions(TimeoutSeconds: 5)).ToListAsync());

        Assert.Contains("5 seconds", ex.Message);
        Assert.Contains(createdJobId!, ex.Message);
        Assert.NotNull(cancelledRef);
        Assert.Equal(createdJobId, cancelledRef!.JobId);
        mock.Verify(
            c => c.GetQueryResultsAsync(It.IsAny<JobReference>(), It.IsAny<GetQueryResultsOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        mock.Verify(
            c => c.CancelJobAsync(It.IsAny<JobReference>(), It.IsAny<CancelJobOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CallerCancellationDuringWait_CancelsJobWithFreshTokenAndPropagatesCancellation()
    {
        var mock = new Mock<BigQueryClient>();
        using var cts = new CancellationTokenSource();
        CancellationToken cancelCallToken = default;
        string? createdJobId = null;

        mock.Setup(c => c.CreateQueryJobAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<BigQueryParameter>>(),
                It.IsAny<QueryOptions>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IEnumerable<BigQueryParameter> _, QueryOptions opts, CancellationToken _) =>
            {
                createdJobId = opts.JobId;
                return Task.FromResult(MakeJob(mock, opts.JobId!));
            });

        mock.Setup(c => c.GetQueryResultsAsync(
                It.IsAny<JobReference>(), It.IsAny<GetQueryResultsOptions>(), It.IsAny<CancellationToken>()))
            .Returns((JobReference _, GetQueryResultsOptions _, CancellationToken ct) =>
            {
                cts.Cancel();
                return Task.FromCanceled<BigQueryResults>(ct);
            });

        mock.Setup(c => c.CancelJobAsync(
                It.IsAny<JobReference>(), It.IsAny<CancelJobOptions>(), It.IsAny<CancellationToken>()))
            .Returns((JobReference reference, CancelJobOptions _, CancellationToken ct) =>
            {
                cancelCallToken = ct;
                return Task.FromResult(MakeJob(mock, reference.JobId));
            });

        var ds = CreateDataSource(mock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ds.ExecuteRawSql("SELECT 1", null, new RawSqlExecutionOptions(TimeoutSeconds: 10), cts.Token)
                .ToListAsync());

        Assert.False(cancelCallToken.IsCancellationRequested);
        mock.Verify(
            c => c.CancelJobAsync(
                It.Is<JobReference>(r => r.JobId == createdJobId),
                It.IsAny<CancelJobOptions>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CancelFailureOnTimeout_DoesNotMaskTimeoutExecutionException()
    {
        var mock = new Mock<BigQueryClient>();

        mock.Setup(c => c.CreateQueryJobAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<BigQueryParameter>>(),
                It.IsAny<QueryOptions>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IEnumerable<BigQueryParameter> _, QueryOptions opts, CancellationToken _) =>
                Task.FromResult(MakeJob(mock, opts.JobId!)));

        mock.Setup(c => c.GetQueryResultsAsync(
                It.IsAny<JobReference>(), It.IsAny<GetQueryResultsOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("wait expired"));

        mock.Setup(c => c.CancelJobAsync(
                It.IsAny<JobReference>(), It.IsAny<CancelJobOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("cancel network error"));

        var ds = CreateDataSource(mock);

        var ex = await Assert.ThrowsAsync<ExecutionException>(() =>
            ds.ExecuteRawSql("SELECT 1", null, new RawSqlExecutionOptions(TimeoutSeconds: 4)).ToListAsync());

        Assert.Contains("4 seconds", ex.Message);
    }
}
