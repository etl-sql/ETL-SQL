using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ETL_SQL.Connectors.BigQuery;
using ETL_SQL.Connectors.Snowflake;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Tests.Integration;
using Google.Apis.Bigquery.v2;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Cloud.BigQuery.V2;
using Snowflake.Data.Client;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>#636: there is no Snowflake or BigQuery to test with. These tests check what their own client libraries send.</summary>
[Trait("CompatBreak", "0.25")]
public sealed class WarehouseValueTests
{
    public static TheoryData<string> Types => new(TypeCatalog.All.Select(type => type.Name));

    [Theory]
    [MemberData(nameof(Types))]
    public void TheSnowflakeClient_SendsEveryValue(string type)
    {
        foreach (var value in TypeLimits.Of(type)) Assert.Equal(ExpectedOfSnowflake(value), SentToSnowflake(value));
    }

    [Fact]
    public void TheSnowflakeClient_SendsADayAndATimeWithTheirTypes()
    {
        Assert.Equal(("DATE", "1798070400000"), SentWithType(new DateOnly(2026, 12, 24)));
        Assert.Equal(("TIME", "3723500000000"), SentWithType(new TimeOnly(1, 2, 3, 500)));
        Assert.Equal(("TIMESTAMP_TZ", "0 1080"), SentWithType(DateTimeOffset.UnixEpoch.ToOffset(TimeSpan.FromHours(-6))));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public async Task TheBigQueryClient_SendsEveryValue(string type)
    {
        var values = TypeLimits.Of(type);
        var transport = new Capture();
        using var service = new BigqueryService(new BaseClientService.Initializer { HttpClientFactory = new Clients(transport), ApplicationName = "ETLSQL-test" });
        var target = new BigQueryDataSource(ETL_SQL.Core.Common.SystemExecutionContext.Instance, "project=test-project", "dataset.target", null, new BigQueryClientImpl("test-project", service));

        await target.WriteBatches(new TypedSource(type, [.. values.Select((value, i) => ($"{i}", value))]).ReadBatches(), append: true);

        var sent = transport.Body!.RootElement.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("json").TryGetProperty("v", out var v) ? v.ToString() : "").ToArray();
        if (type is "FLOAT" or "REAL")
            Assert.Equal(values.Select(value => value == null ? "" : $"{Convert.ToDouble($"{value:R}", CultureInfo.InvariantCulture):R}"), sent.Select(text => text == "" ? "" : $"{double.Parse(text, CultureInfo.InvariantCulture):R}"));
        else
            Assert.Equal(values.Select(ExpectedOfBigQuery), sent);
    }

    [Fact]
    public void ABigQueryNumber_IsADecimal()
    {
        Assert.Equal(12.5m, BigQueryDataSource.FromField(BigQueryNumeric.Parse("12.5"), "n"));
        Assert.Equal(1m / 3, BigQueryDataSource.FromField(BigQueryBigNumeric.Parse("0.3333333333333333333333333333"), "n"));
        var error = Assert.Throws<ExecutionException>(() => BigQueryDataSource.FromField(BigQueryBigNumeric.Parse("123456789012345678901234567890123"), "n"));
        Assert.Contains("CAST(n AS STRING)", error.Message);
        Assert.DoesNotContain("1234567", error.Message);
    }

    private static string? SentToSnowflake(object? value) => SentWithType(value).Text;

    private static (string Type, string? Text) SentWithType(object? value)
    {
        var parameter = new SnowflakeDbParameter();
        SnowflakeDataSource.Bind(parameter, value);
        var convert = typeof(SnowflakeDbParameter).Assembly.GetType("Snowflake.Data.Core.SFDataConverter")!
            .GetMethod("CSharpTypeValToSfTypeVal", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var sent = (Tuple<string, string>)convert.Invoke(null, [parameter.DbType, parameter.Value])!;
        return (sent.Item1, sent.Item2);
    }

    private static string? ExpectedOfSnowflake(object? value) => value switch
    {
        null => null,
        byte[] bytes => Convert.ToHexStringLower(bytes),
        DateOnly date => $"{(date.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400000L}",
        TimeSpan time => Nanoseconds(time.Ticks),
        DateTime moment => Nanoseconds(moment.Ticks - DateTime.UnixEpoch.Ticks),
        DateTimeOffset moment => $"{Nanoseconds(moment.UtcTicks - DateTime.UnixEpoch.Ticks)} {moment.Offset.TotalMinutes + 1440}",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    private static string Nanoseconds(long ticks) => ticks == 0 ? "0" : $"{ticks}00";

    /// <summary>JSON, as the BigQuery documentation describes it for each type.</summary>
    private static string ExpectedOfBigQuery(object? value) => value switch
    {
        null => "",
        byte[] bytes => Convert.ToBase64String(bytes),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeSpan time => (DateTime.UnixEpoch + time).ToString("HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
        DateTime moment => moment.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset moment => moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFF'Z'", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
    };

    private sealed class Clients(HttpMessageHandler handler) : Google.Apis.Http.IHttpClientFactory
    {
        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args)
        {
            var client = new ConfigurableHttpClient(new ConfigurableMessageHandler(handler));
            foreach (var initializer in args.Initializers) initializer.Initialize(client);
            return client;
        }
    }

    private sealed class Capture : HttpMessageHandler
    {
        public JsonDocument? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await using var raw = await request.Content!.ReadAsStreamAsync(cancellationToken);
            await using var input = request.Content.Headers.ContentEncoding.Contains("gzip")
                ? new System.IO.Compression.GZipStream(raw, System.IO.Compression.CompressionMode.Decompress)
                : raw;
            Body = await JsonDocument.ParseAsync(input, cancellationToken: cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }
}
