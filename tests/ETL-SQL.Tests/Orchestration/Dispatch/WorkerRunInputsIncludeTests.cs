using System.Collections.Generic;
using System.IO;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Record 46a B-3 in a one-shot child: the include manifest admission binds travels in the worker's stdin run inputs,
/// is parsed strictly, and is attached by the worker for the whole run.
/// </summary>
public sealed class WorkerRunInputsIncludeTests
{
    private static readonly string Digest = new('a', 64);
    private static readonly string Name = Path.GetFullPath("included.etlsql");

    private static WorkerRunInputs With(IReadOnlyList<BoundArtifact>? includes) =>
        new(new Dictionary<string, string>(), null, 0, includes);

    [Fact]
    public void TheManifestRoundTrips()
    {
        var parsed = WorkerRunInputs.Parse(With([new BoundArtifact(Name, Digest)]).Serialize());
        Assert.Equal([new BoundArtifact(Name, Digest)], parsed.Includes);
    }

    [Fact]
    public void TheSnapshotTextRoundTrips()
    {
        const string text = "PRINT 'snapshot é中';\n";
        var artifact = new BoundArtifact(Name, ArtifactBinding.DigestOf(text), text);
        Assert.Equal([artifact], WorkerRunInputs.Parse(With([artifact]).Serialize()).Includes);
    }

    [Fact]
    public void ASnapshotTextThatDoesNotMatchItsDigestFailsClosed()
    {
        var payload = "{\"v\":1,\"variables\":{},\"includes\":[{\"name\":\"a\",\"sha256\":\"" + ArtifactBinding.DigestOf("PRINT 1;")
            + "\",\"text\":\"PRINT 2;\"}]}";
        Assert.Throws<InvalidDataException>(() => WorkerRunInputs.Parse(payload));
        Assert.Throws<InvalidDataException>(() => With([new BoundArtifact(Name, ArtifactBinding.DigestOf("PRINT 1;"), "PRINT 2;")]).Serialize());
        Assert.Throws<System.ArgumentException>(() => new ArtifactBinding([new BoundArtifact(Name, ArtifactBinding.DigestOf("PRINT 1;"), "PRINT 2;")]));
    }

    [Fact]
    public void AnAttachedSnapshotServesItsTextAndNothingElse()
    {
        using (With([new BoundArtifact(Name, ArtifactBinding.DigestOf("PRINT 1;"), "PRINT 1;")]).AttachIncludes())
        {
            Assert.Equal("PRINT 1;", ArtifactBinding.AdmittedText(Name));
            Assert.Null(ArtifactBinding.AdmittedText(Path.GetFullPath("other.etlsql")));
        }
        Assert.Null(ArtifactBinding.AdmittedText(Name));
    }

    [Fact]
    public void AnEmptyManifestStaysPresentAndNoManifestStaysAbsent()
    {
        Assert.Empty(WorkerRunInputs.Parse(With([]).Serialize()).Includes!);
        Assert.Null(WorkerRunInputs.Parse(With(null).Serialize()).Includes);
    }

    [Theory]
    [InlineData("{\"v\":1,\"variables\":{},\"includes\":{}}")]
    [InlineData("{\"v\":1,\"variables\":{},\"includes\":[\"x\"]}")]
    [InlineData("{\"v\":1,\"variables\":{},\"includes\":[{\"name\":\"a\"}]}")]
    [InlineData("{\"v\":1,\"variables\":{},\"includes\":[{\"name\":\"a\",\"sha256\":\"ABC\"}]}")]
    [InlineData("{\"v\":1,\"variables\":{},\"includes\":[{\"name\":\"a\",\"sha256\":\"abc\"}]}")]
    [InlineData("{\"v\":1,\"variables\":{},\"includes\":[{\"name\":\"\",\"sha256\":\"" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "\"}]}")]
    [InlineData("{\"v\":1,\"variables\":{},\"includes\":[{\"name\":\"a\",\"sha256\":\"" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "\",\"extra\":\"x\"}]}")]
    [InlineData("{\"v\":1,\"variables\":{},\"includes\":[{\"name\":\"a\",\"sha256\":\"" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "\"},{\"name\":\"a\",\"sha256\":\"" + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" + "\"}]}")]
    [InlineData("{\"v\":1,\"variables\":{},\"includes\":[],\"includes\":[]}")]
    public void AMalformedManifestFailsClosed(string payload)
    {
        var ex = Assert.Throws<InvalidDataException>(() => WorkerRunInputs.Parse(payload));
        Assert.Equal(WorkerRunInputs.InvalidPayloadMessage, ex.Message);
    }

    [Fact]
    public void AnInvalidManifestIsNeverWritten()
    {
        Assert.Throws<InvalidDataException>(() => With([new BoundArtifact(Name, "not-a-digest")]).Serialize());
    }

    [Fact]
    public void AttachingTheManifestBindsTheRunUntilDisposed()
    {
        using (With([new BoundArtifact(Name, ArtifactBinding.DigestOf("PRINT 1;"))]).AttachIncludes())
        {
            ArtifactBinding.VerifyIncluded(Name, "PRINT 1;");
            Assert.Throws<ExecutionException>(() => ArtifactBinding.VerifyIncluded(Name, "PRINT 2;"));
            Assert.Throws<ExecutionException>(() => ArtifactBinding.VerifyIncluded(Path.GetFullPath("other.etlsql"), "PRINT 1;"));
        }
        Assert.Null(ArtifactBinding.Current);
        Assert.Null(With(null).AttachIncludes());
    }
}
