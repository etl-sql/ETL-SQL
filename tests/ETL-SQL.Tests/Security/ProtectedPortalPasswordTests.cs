using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Portal;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>A protected value can be a Portal user's password. Synthetic values only.</summary>
public sealed class ProtectedPortalPasswordTests
{
    private const string Marker = "Synth+Mark\"7";

    [Theory]
    [InlineData("CREATE USER 'ann' WITH (EMAIL = 'a@example.test', PASSWORD = @s, ROLE = Viewer);", HttpStatusCode.OK)]
    [InlineData("ALTER USER 'bob' SET PASSWORD = @s;", HttpStatusCode.OK)]
    [InlineData("CREATE USER 'ann' WITH (EMAIL = 'a@example.test', PASSWORD = @s, ROLE = Viewer);", HttpStatusCode.BadRequest)]
    [InlineData("ALTER USER 'bob' SET PASSWORD = @s;", HttpStatusCode.BadRequest)]
    public async Task AProtectedPassword_ReachesOnlyThePasswordField(string command, HttpStatusCode answer)
    {
        var (portal, output) = await Run(command, answer);

        var sent = Assert.Single(portal.Writes);
        Assert.Equal(Marker, sent.GetProperty(command.StartsWith("ALTER") ? "NewPassword" : "Password").GetString());
        Assert.DoesNotContain("Mark", output);
        Assert.Equal(answer != HttpStatusCode.OK, output.Contains("Portal API error"));
    }

    /// <summary>The Portal would store the reference text itself, which anyone can guess.</summary>
    [Theory]
    [InlineData("CREATE USER 'ann' WITH (EMAIL = 'a@example.test', PASSWORD = 'SECRET:pw', ROLE = Viewer);")]
    [InlineData("ALTER USER 'bob' SET PASSWORD = 'SECRET:pw';")]
    [InlineData("ALTER USER 'bob' SET PASSWORD = '${PW}';")]
    public async Task AnUnresolvedReference_IsNotSetAsThePassword(string command)
    {
        var (portal, output) = await Run(command, HttpStatusCode.OK);
        Assert.Empty(portal.Writes);
        Assert.Contains(command.StartsWith("CREATE") ? "user 'ann'" : "user 'bob'", output);
        Assert.Contains("reference", output);
    }

    private static async Task<(FakePortal Portal, string Output)> Run(string command, HttpStatusCode answer)
    {
        var portal = new FakePortal(answer);
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var log = new StringBuilder();
        using var http = new HttpClient(portal) { BaseAddress = new Uri("http://localhost/") };
        eval.Connections["portal"] = new PortalDataSource(http, "admin", "synthetic-admin", eval.Logger);
        var script = $"DECLARE @s SECRET INPUT; EXECUTE portal BEGIN {command} END;";
        eval.DeclareVariable("@s", Marker, new VariableMetadata { IsInput = true, IsDeclared = false });
        try { await eval.Evaluate(TestHelpers.Parse(script)); }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { log.AppendLine(ex.ToString()); }
        return (portal, log + string.Join("\n", eval.Messages.Select(m => m.Message)));
    }

    /// <summary>Knows the user "bob", records every write, and repeats the request body in its errors.</summary>
    private sealed class FakePortal(HttpStatusCode answer) : HttpMessageHandler
    {
        public List<System.Text.Json.JsonElement> Writes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/auth/login")) return Json(HttpStatusCode.OK, "{\"token\":\"t\",\"expiresAt\":\"2099-01-01T00:00:00Z\"}");
            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, path.Contains("/admin/users")
                    ? "{\"items\":[{\"id\":7,\"username\":\"bob\"}],\"totalCount\":1,\"page\":1,\"pageSize\":50}" : "{}");
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Writes.Add(System.Text.Json.JsonDocument.Parse(body).RootElement);
            return Json(answer, answer == HttpStatusCode.OK ? "{}"
                : $"{{\"errors\":[\"rejected value {Marker}\", {System.Text.Json.JsonSerializer.Serialize(body)}]}}");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string text) =>
            new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }
}
