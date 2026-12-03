using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Connectors.BigQuery;
using ETL_SQL.Core.Common;
using Google.Apis.Bigquery.v2.Data;
using Google.Cloud.BigQuery.V2;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// EX12: a transient failure after BigQuery accepted a job must not submit the job again. The old
/// code retried all of <c>ExecuteQueryAsync</c>, so a timeout while waiting for a <c>MERGE</c> that
/// had already run started a second <c>MERGE</c>.
/// </summary>
[Trait("Connector", "BIGQUERY")]
[Trait("CertificationClass", "MetadataOnly")]
public class BigQueryJobRetryTests
{
    /// <summary>
    /// A client that accepts every job it is sent and loses the response to the first one. It
    /// answers 409 for a job ID it already holds, as BigQuery does.
    /// </summary>
    private sealed class LosesFirstResponseClient
    {
        public readonly List<string> Submitted = new();
        public readonly Mock<BigQueryClient> Mock = new();

        public LosesFirstResponseClient()
        {
            Mock.Setup(c => c.ExecuteQueryAsync(It.IsAny<string>(), It.IsAny<IEnumerable<BigQueryParameter>>(),
                    It.IsAny<QueryOptions>(), It.IsAny<GetQueryResultsOptions>(), It.IsAny<CancellationToken>()))
                .Returns(() => Submit(Guid.NewGuid().ToString("N"), () => Task.FromResult(Results())));

            Mock.Setup(c => c.CreateQueryJobAsync(It.IsAny<string>(), It.IsAny<IEnumerable<BigQueryParameter>>(),
                    It.IsAny<QueryOptions>(), It.IsAny<CancellationToken>()))
                .Returns((string _, IEnumerable<BigQueryParameter> _, QueryOptions options, CancellationToken _) =>
                {
                    var jobId = options?.JobId ?? Guid.NewGuid().ToString("N");
                    if (Submitted.Contains(jobId))
                        throw new Google.GoogleApiException("bigquery", "Already Exists: Job " + jobId)
                        { HttpStatusCode = HttpStatusCode.Conflict };
                    return Submit(jobId, () => Task.FromResult(Job(jobId)));
                });

            Mock.Setup(c => c.GetJobAsync(It.IsAny<JobReference>(), It.IsAny<GetJobOptions>(), It.IsAny<CancellationToken>()))
                .Returns((JobReference reference, GetJobOptions _, CancellationToken _) => Task.FromResult(Job(reference.JobId)));

            Mock.Setup(c => c.GetQueryResultsAsync(It.IsAny<JobReference>(), It.IsAny<GetQueryResultsOptions>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Results()));
        }

        private Task<T> Submit<T>(string jobId, Func<Task<T>> respond)
        {
            Submitted.Add(jobId);
            // The job is accepted; the response to the first one is lost.
            return Submitted.Count == 1 ? Task.FromException<T>(new TimeoutException("response lost")) : respond();
        }

        private BigQueryJob Job(string jobId) => new(Mock.Object, new Job
        {
            JobReference = new JobReference { ProjectId = "p", JobId = jobId },
            Status = new JobStatus { State = "DONE" },
        });

        private BigQueryResults Results() => new(Mock.Object, new GetQueryResultsResponse
        {
            JobComplete = true,
            JobReference = new JobReference { ProjectId = "p", JobId = "j" },
            Rows = new List<TableRow>(),
            TotalRows = 0,
        }, null, new GetQueryResultsOptions());
    }

    [Fact]
    public async Task ALostResponse_DoesNotSubmitTheQueryAgain()
    {
        var client = new LosesFirstResponseClient();
        var ds = new BigQueryDataSource(SystemExecutionContext.Instance, "project=p;dataset=d;", null,
            new Dictionary<string, string> { ["PROJECT_ID"] = "p", ["DATASET"] = "d" }, client.Mock.Object);

        await ds.ExecuteRawSql("MERGE d.t USING d.s ON t.id = s.id WHEN MATCHED THEN UPDATE SET v = s.v")
            .ToListAsync();

        Assert.Single(client.Submitted);
    }
}
