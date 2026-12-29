using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// AC-5: every engine handler or service that performs a user-target write through
/// <c>MutationGuard.WriteBatches</c>, <c>WriteOwnedBatches</c>, or <c>DestinationReplacement.ReplaceAsync/RewriteAsync/StoreResultAsync</c>
/// must either record per-target outcomes via <c>WriteOutcomeTracker</c>/<c>TargetWriteOutcomes</c>
/// or appear in the explicit excluded list with its reason.
/// </summary>
public sealed class TargetWriteHookSweepTests
{
    private static readonly Regex WriteCall = new(
        @"\b(?:MutationGuard\.(?:WriteBatches|WriteOwnedBatches|WriteColumnBatches|ReplaceChecked)\s*\(|DestinationReplacement\.(?:ReplaceAsync|RewriteAsync|WriteWholeAsync|AppendFromItselfAsync)\s*\(|DestinationReplacement\.StoreResultAsync\s*\([^;\r\n]*,[^;\r\n]*,[^;\r\n]*,)",
        RegexOptions.Compiled);

    private static readonly Regex HookCall = new(
        @"\b(?:WriteOutcomeTracker|TargetWriteOutcomes)\.",
        RegexOptions.Compiled);

    private static readonly HashSet<string> ExcludedNonUserTargetFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        // Engine-internal or non-user-target writes (DESIGN-166 §2.3)
        "Engines/StarSources.cs",
        "Handlers/AlterTableStatementHandler.cs",
        "Handlers/AssertJobStatementHandler.cs",       // notification alert payload
        "Handlers/DeleteStatementHandler.cs",          // PO D-4: UPDATE/DELETE rows are not counted in ROWS_WRITTEN
        "Handlers/EmailStatementHandler.cs",           // email submission; deferred streaming sink (PO D-7)
        "Handlers/ReplayQuarantineStatementHandler.cs", // replay source/status plumbing
        "Handlers/UpdateStatementHandler.cs",          // PO D-4: UPDATE/DELETE rows are not counted in ROWS_WRITTEN
        "Services/DestinationReplacement.cs",           // shared helper; StoreResultAsync(3-arg) hooks inside and callers hook around ReplaceAsync/4-arg StoreResultAsync
        "Services/TempTableStorageRouter.cs",           // internal storage migration
    };

    [Fact]
    public void EveryEngineWriteSite_IsHookedOrExplicitlyExcluded()
    {
        var engineRoot = Path.Combine(FindRepoRoot(), "src", "ETL-SQL.Engine");
        var unhooked = FindUnhookedFiles(engineRoot, ExcludedNonUserTargetFiles);

        Assert.True(
            unhooked.Count == 0,
            "Engine files with unhooked target writes: " + string.Join(", ", unhooked.Order()));
    }

    [Fact]
    public void DestinationReplacementStoreResultAsync_HooksWriteOutcomeTracker()
    {
        var path = Path.Combine(FindRepoRoot(), "src", "ETL-SQL.Engine", "Services", "DestinationReplacement.cs");
        var source = File.ReadAllText(path);
        Assert.Contains("StoreResultAsync(IExecutionContext context, string destinationName, DataTable result", source);
        Assert.Contains("WriteOutcomeTracker.BeginTargetWrite(context, targetRef, destination, statement)", source);
    }

    [Fact]
    public void SweepNegativeControl_DetectsUnhookedSyntheticWriteSite()
    {
        var tempDir = Directory.CreateTempSubdirectory("etlsql-sweep-nc-");
        try
        {
            var handlers = Directory.CreateDirectory(Path.Combine(tempDir.FullName, "Handlers"));
            File.WriteAllText(
                Path.Combine(handlers.FullName, "UnhookedSampleHandler.cs"),
                "class UnhookedSampleHandler { void Run() { MutationGuard.WriteBatches(dest, batches); } }");

            var unhooked = FindUnhookedFiles(tempDir.FullName, ExcludedNonUserTargetFiles);
            Assert.Contains("Handlers/UnhookedSampleHandler.cs", unhooked);
        }
        finally
        {
            Directory.Delete(tempDir.FullName, recursive: true);
        }
    }

    [Fact]
    public void SweepNegativeControl_DetectsUnhookedDestinationReplacementCaller()
    {
        var tempDir = Directory.CreateTempSubdirectory("etlsql-sweep-dr-nc-");
        try
        {
            var handlers = Directory.CreateDirectory(Path.Combine(tempDir.FullName, "Handlers"));
            File.WriteAllText(
                Path.Combine(handlers.FullName, "UnhookedReplaceHandler.cs"),
                "class UnhookedReplaceHandler { Task Run() => DestinationReplacement.ReplaceAsync(ctx, name, dest, true, batches, ct); }");

            var unhooked = FindUnhookedFiles(tempDir.FullName, ExcludedNonUserTargetFiles);
            Assert.Contains("Handlers/UnhookedReplaceHandler.cs", unhooked);
        }
        finally
        {
            Directory.Delete(tempDir.FullName, recursive: true);
        }
    }

    private static List<string> FindUnhookedFiles(string engineRoot, HashSet<string> excluded)
    {
        var findings = new List<string>();
        foreach (var file in Directory.GetFiles(engineRoot, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(engineRoot, file).Replace('\\', '/');
            if (excluded.Contains(relative)) continue;

            var source = File.ReadAllText(file);
            if (WriteCall.IsMatch(source) && !HookCall.IsMatch(source))
                findings.Add(relative);
        }
        return findings;
    }

    private static string FindRepoRoot([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", ".."));
}
