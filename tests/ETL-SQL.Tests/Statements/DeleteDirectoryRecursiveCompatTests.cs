using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>
/// A local DELETE DIRECTORY removes a non-empty directory only when the script says RECURSIVE = ON.
/// Before 0.24 it always deleted the whole tree and ignored RECURSIVE = OFF (#310). DELETE
/// DIRECTORY_CONTENTS follows the same rule for subdirectories (#312).
/// </summary>
[Trait("CompatBreak", "0.24.0")]
public sealed class DeleteDirectoryRecursiveCompatTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql_del_" + Guid.NewGuid().ToString("N"));

    public DeleteDirectoryRecursiveCompatTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static async Task Run(string sql)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.RedirectOutput = true;
        await evaluator.Evaluate(TestHelpers.Parse(sql));
    }

    [Theory]
    [InlineData("DIRECTORY CONTENTS")]
    [InlineData("DIRECTORY_CONTENTS")]
    public async Task ContentsSpellingsKeepParentAndRequireRecursive(string operation)
    {
        var file = AddNestedFile();
        var sql = $"DELETE {operation} '{_dir}' WITH (RECURSIVE = ON);";
        var parsed = TestHelpers.Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        Assert.StartsWith("DELETE DIRECTORY CONTENTS ", Assert.Single(parsed.Statements).ToSql());
        await Assert.ThrowsAnyAsync<ExecutionException>(() => Run($"SET WHAT_IF ON; DELETE {operation} '{_dir}';"));
        Assert.True(File.Exists(file));
        await Run("SET WHAT_IF ON; " + sql);
        Assert.True(File.Exists(file));
        await Run(sql);
        Assert.True(Directory.Exists(_dir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_dir));
    }

    private string AddNestedFile()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_dir, "sub")).FullName;
        var file = Path.Combine(sub, "keep.txt");
        File.WriteAllText(file, "data");
        return file;
    }

    [Theory]
    [InlineData("")]
    [InlineData(" WITH (RECURSIVE = OFF)")]
    [InlineData(" WITH (RECURSIVE = FALSE)")]
    [InlineData(" WITH (RECURSIVE = 0)")]
    public async Task NonEmpty_WithoutRecursiveOn_FailsAndDeletesNothing(string options)
    {
        var file = AddNestedFile();
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => Run($"DELETE DIRECTORY '{_dir}'{options};"));
        Assert.Contains("is not empty. Specify WITH (RECURSIVE = ON)", error.Message);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task ContainingOnlyAnEmptySubdirectory_IsNotEmpty()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        await Assert.ThrowsAnyAsync<ExecutionException>(() => Run($"DELETE DIRECTORY '{_dir}';"));
        Assert.True(Directory.Exists(Path.Combine(_dir, "sub")));
    }

    [Theory]
    [InlineData("ON")]
    [InlineData("TRUE")]
    [InlineData("1")]
    public async Task NonEmpty_WithRecursiveOn_DeletesTheTree(string on)
    {
        AddNestedFile();
        await Run($"DELETE DIRECTORY '{_dir}' WITH (RECURSIVE = {on});");
        Assert.False(Directory.Exists(_dir));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" WITH (RECURSIVE = OFF)")]
    public async Task Empty_IsDeletedWithoutRecursive(string options)
    {
        await Run($"DELETE DIRECTORY '{_dir}'{options};");
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task WhatIf_NonEmptyWithoutRecursiveOn_FailsLikeTheRunWould()
    {
        var file = AddNestedFile();
        await Assert.ThrowsAnyAsync<ExecutionException>(() => Run($"SET WHAT_IF ON; DELETE DIRECTORY '{_dir}';"));
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" WITH (RECURSIVE = OFF)")]
    [InlineData(" WITH (RECURSIVE = 0)")]
    public async Task Contents_WithSubdirectory_WithoutRecursiveOn_FailsAndDeletesNothing(string options)
    {
        var nested = AddNestedFile();
        var empty = Directory.CreateDirectory(Path.Combine(_dir, "empty")).FullName;
        var top = Path.Combine(_dir, "top.txt");
        File.WriteAllText(top, "data");
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(
            () => Run($"DELETE DIRECTORY_CONTENTS '{_dir}'{options};"));
        Assert.Contains("has subdirectories. Specify WITH (RECURSIVE = ON)", error.Message);
        Assert.True(File.Exists(top));
        Assert.True(File.Exists(nested));
        Assert.True(Directory.Exists(empty));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" WITH (RECURSIVE = OFF)")]
    public async Task Contents_WithFilesOnly_IsEmptiedWithoutRecursive(string options)
    {
        File.WriteAllText(Path.Combine(_dir, "top.txt"), "data");
        await Run($"DELETE DIRECTORY_CONTENTS '{_dir}'{options};");
        Assert.True(Directory.Exists(_dir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_dir));
    }

    [Fact]
    public async Task Contents_WithRecursiveOn_EmptiesTheTreeAndKeepsTheDirectory()
    {
        AddNestedFile();
        await Run($"DELETE DIRECTORY_CONTENTS '{_dir}' WITH (RECURSIVE = ON);");
        Assert.True(Directory.Exists(_dir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_dir));
    }

    [Fact]
    public async Task Contents_WhatIf_WithSubdirectoryWithoutRecursiveOn_FailsLikeTheRunWould()
    {
        var nested = AddNestedFile();
        await Assert.ThrowsAnyAsync<ExecutionException>(() => Run($"SET WHAT_IF ON; DELETE DIRECTORY_CONTENTS '{_dir}';"));
        Assert.True(File.Exists(nested));
    }
}
