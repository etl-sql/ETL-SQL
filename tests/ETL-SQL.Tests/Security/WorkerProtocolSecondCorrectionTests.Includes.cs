using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>The scripts a run may include travel in its assignment, with the texts that were admitted.</summary>
public sealed partial class WorkerProtocolSecondCorrectionTests
{
    private static BoundArtifact Included(string name, string text) => new(name, ArtifactBinding.DigestOf(text), text);

    private WorkerAssignment WithIncludes(params BoundArtifact[] includes)
    {
        var path = Path.Combine(Path.GetTempPath(), "run", "job.etlsql");
        var route = Route(path, Encoding.UTF8.GetBytes("SELECT 1 AS Val;\n"));
        return WorkerAssignmentFactory.Create(route with { Includes = new ArtifactBinding(includes) }, Context(), DateTimeOffset.UtcNow);
    }

    private static string FileName(string name) => Path.Combine(Path.GetTempPath(), name);

    [Fact]
    public void IN_IncludedScriptsRoundTripInCanonicalOrder()
    {
        var assignment = WithIncludes(Included("orch://b/x.etlsql?version=2", "SELECT 'é' AS a;"), Included(FileName("a.etlsql"), ""));

        var read = WorkerAssignmentReader.Read(WorkerAssignmentWriter.Serialize(assignment), DateTimeOffset.UtcNow);

        Assert.Equal(2, read.Includes.Count);
        Assert.Equal(assignment.Includes, read.Includes);
        Assert.Equal(read.Includes.Select(i => i.CanonicalName).Order(StringComparer.Ordinal), read.Includes.Select(i => i.CanonicalName));
        Assert.Equal(WorkerAssignmentWriter.Serialize(assignment), WorkerAssignmentWriter.Serialize(read));
    }

    /// <summary>The digest of the inputs, which the result is bound to, changes with an included text.</summary>
    [Fact]
    public void IN_TheInputsDigestCoversTheIncludedScripts()
    {
        var none = WithIncludes();
        string With(params BoundArtifact[] includes) => WorkerExecutionInputs.Digest(none with { Includes = includes });

        var digests = new[] { With(), With(Included(FileName("a.etlsql"), "SELECT 1;")), With(Included(FileName("a.etlsql"), "SELECT 2;")), With(Included(FileName("b.etlsql"), "SELECT 1;")) };
        Assert.Equal(4, digests.Distinct().Count());
        Assert.Null(JsonNode.Parse(WorkerAssignmentWriter.Serialize(none))!["script"]!["includes"]);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("text")]
    [InlineData("digest")]
    [InlineData("no-text")]
    [InlineData("extra")]
    [InlineData("relative")]
    [InlineData("not-canonical")]
    [InlineData("control")]
    [InlineData("twice")]
    [InlineData("order")]
    [InlineData("too-long")]
    [InlineData("not-a-list")]
    public void IN_AMalformedListIsRejected(string defect)
    {
        var assignment = WithIncludes(Included(FileName("a.etlsql"), "SELECT 1;"), Included(FileName("b.etlsql"), "SELECT 2;"));
        var body = Body(assignment, b =>
        {
            var list = b["script"]!["includes"]!.AsArray();
            var first = list[0]!.AsObject();
            // Alone in the list, so that only the name itself can be wrong and not the order.
            if (defect is "relative" or "not-canonical" or "control") list.RemoveAt(1);
            switch (defect)
            {
                case "empty": b["script"]!["includes"] = new JsonArray(); break;
                case "text": first["text"] = "SELECT 3;"; break;
                case "digest": first["sha256"] = first["sha256"]!.GetValue<string>().ToUpperInvariant(); break;
                case "no-text": first["text"] = null; break;
                case "extra": first["path"] = "x"; break;
                case "relative": first["name"] = "a.etlsql"; break;
                case "not-canonical": first["name"] = Path.Combine(Path.GetTempPath(), "x", "..", "a.etlsql"); break;
                case "control": first["name"] = "orch://b/a\n.etlsql"; break;
                case "twice": list[1] = first.DeepClone(); break;
                case "order": (list[0], list[1]) = (list[1]!.DeepClone(), first.DeepClone()); break;
                case "too-long":
                    var text = new string('x', WorkerAssignmentReader.MaximumIncludeChars);
                    (first["text"], first["sha256"]) = (text, ArtifactBinding.DigestOf(text));
                    break;
                case "not-a-list": b["script"]!["includes"] = "x"; break;
            }
        });

        Assert.Throws<WorkerProtocolException>(() => WorkerAssignmentReader.Read(body, DateTimeOffset.UtcNow));
    }

    /// <summary>The digest in the binding is over what was issued, so a worker refuses a list that was replaced as a whole.</summary>
    [Fact]
    public async Task IN_AWorkerRefusesAReplacedInclude()
    {
        var run = Path.Combine(_dir, "in-replaced", "run");
        Directory.CreateDirectory(run);
        var path = Path.Combine(run, "job.etlsql");
        var bytes = Encoding.UTF8.GetBytes("SELECT 1 AS Val;\n");
        File.WriteAllBytes(path, bytes);
        var issued = WorkerAssignmentFactory.Create(
            Route(path, bytes) with { Includes = new ArtifactBinding([Included(FileName("a.etlsql"), "SELECT 1;")]) }, Context(), DateTimeOffset.UtcNow);
        var replaced = issued with { Includes = [Included(FileName("a.etlsql"), "SELECT 2;")] };

        AssertFixedRejection(await DriveWorkerAsync(Body(replaced), Bound, Marker(issued)), "W218");
    }
}
