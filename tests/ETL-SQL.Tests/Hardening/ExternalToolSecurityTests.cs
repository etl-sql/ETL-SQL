using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Security;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Hardening;

public sealed class ExternalToolSecurityTests : IDisposable
{
    private readonly string _tempRoot;

    [Fact]
    public void XT08_FixedDashApprovalBindsBothFilesToTheSameGeneration()
    {
        var root = Path.Combine(_tempRoot, "artifacts");
        var interpreterDigest = new string('a', 64);
        var scriptDigest = new string('b', 64);
        var generation = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            Encoding.ASCII.GetBytes(interpreterDigest + "\n" + scriptDigest)));
        var version = Path.Combine(root, "tool", generation);
        var interpreter = Path.Combine(version, "dash");
        var entry = Path.Combine(version, "entry.sh");
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["COMMAND"] = interpreter,
            ["ARTIFACT_SHA256"] = interpreterDigest,
            ["SCRIPT_PATH"] = entry,
            ["SCRIPT_SHA256"] = scriptDigest
        };

        if (!OperatingSystem.IsLinux())
        {
            Assert.Throws<PlatformNotSupportedException>(() => NativeToolArtifact.Resolve(root, "Tool", "EXECUTABLE", options));
            return;
        }

        var approval = NativeToolArtifact.Resolve(root, "Tool", "EXECUTABLE", options);
        Assert.Equal(interpreter, approval.ExecutablePath);
        Assert.Equal(entry, approval.ScriptPath);
        Assert.Equal(generation, approval.GenerationSha256);

        options["ARGS"] = "{data}";
        var newContract = NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options);
        Assert.Equal(approval.GenerationSha256, newContract.GenerationSha256);
        Assert.NotEqual(approval.ApprovalId, newContract.ApprovalId);

        options["SCRIPT_SHA256"] = new string('c', 64);
        Assert.Throws<InvalidOperationException>(() => NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options));
        options["SCRIPT_SHA256"] = scriptDigest;
        options["SCRIPT_PATH"] = Path.Combine(root, "other.sh");
        Assert.Throws<InvalidOperationException>(() => NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options));
        options["SCRIPT_PATH"] = entry;
        options.Remove("ARTIFACT_SHA256");
        Assert.Throws<ArgumentException>(() => NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options));
    }

    [Fact]
    public async Task XT08_WindowsApprovalRejectsInteractiveExecutionAndNonLocalPaths()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            return;

        const string virtualAccount = @"NT SERVICE\EtlsqlXt08Fixture";
        var root = Path.Combine(_tempRoot, "artifacts");
        var digest = new string('a', 64);
        var version = Path.Combine(root, "tool", digest);
        var executable = Path.Combine(version, "fixture.exe");
        var catalog = Path.Combine(_tempRoot, "catalog", "tool.json");
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["COMMAND"] = executable,
            ["ARTIFACT_SHA256"] = digest
        };

        Assert.Throws<InvalidOperationException>(() => NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options));
        Assert.Throws<InvalidOperationException>(() =>
            NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options, @"NT AUTHORITY\LocalService", catalog));
        var networkError = Assert.Throws<InvalidOperationException>(() =>
            NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options, virtualAccount, @"\\server\catalog\tool.json"));
        Assert.Contains("absolute drive paths", networkError.Message, StringComparison.Ordinal);
        options["COMMAND"] = executable + ":other";
        var streamError = Assert.Throws<InvalidOperationException>(() =>
            NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options, virtualAccount, catalog));
        Assert.Contains("alternate data streams", streamError.Message, StringComparison.Ordinal);
        options["COMMAND"] = executable;

        options["WORKING_DIR"] = root;
        Assert.Throws<InvalidOperationException>(() =>
            NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options, virtualAccount, catalog));
        options["WORKING_DIR"] = version;

        var artifact = NativeToolArtifact.Resolve(root, "tool", "EXECUTABLE", options, virtualAccount, catalog);
        Assert.Equal(executable, artifact.ExecutablePath);
        Assert.Equal(digest, artifact.GenerationSha256);

        using var identity = WindowsIdentity.GetCurrent();
        var serviceSid = new SecurityIdentifier(WellKnownSidType.ServiceSid, null);
        if (!new WindowsPrincipal(identity).IsInRole(serviceSid) || identity.IsSystem)
        {
            var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => artifact.OpenForLaunchAsync(default));
            Assert.Contains("virtual service token", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task XT08_WindowsHandleVerifiesPeAndReplacementKeepsAnOpenCatalogSnapshot()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            return;

        var executable = Path.Combine(_tempRoot, "fixture.exe");
        File.Copy(Environment.ProcessPath!, executable);
        using (var verified = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            WindowsNativeToolBoundary.VerifyExecutable(verified, executable);
            Assert.Equal(0, verified.Position);
            Assert.Throws<IOException>(() => new FileStream(executable, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
        }

        var active = Path.Combine(_tempRoot, "active.json");
        var staged = Path.Combine(_tempRoot, "staged.json");
        await File.WriteAllTextAsync(active, "generation-one");
        await File.WriteAllTextAsync(staged, "generation-two");
        using var snapshot = new FileStream(active, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        WindowsNativeToolBoundary.ReplaceCatalogEntry(staged, active);
        using var reader = new StreamReader(snapshot);
        Assert.Equal("generation-one", await reader.ReadToEndAsync());
        Assert.Equal("generation-two", await File.ReadAllTextAsync(active));
    }

    public ExternalToolSecurityTests()
    {
        SecurityEventRuntime.ConfigureLocalOutboxFactory(new SqliteSecurityEventOutboxFactory());
        EnterprisePolicyRuntime.SetCurrent(EffectiveEnterprisePolicy.Standalone);
        _tempRoot = CreateProtectedTestRoot();
    }

    internal static string CreateProtectedTestRoot()
    {
        var baseDir = Path.GetTempPath();
        if (OperatingSystem.IsWindows())
        {
            try
            {
                ToolPathGuard.VerifyAncestorWriteBoundaries(baseDir, ToolCatalogOwnershipMode.PersonalWorkstation);
            }
            catch (UnauthorizedAccessException)
            {
                // Host %TEMP% grants write/delete-child to extra principals (e.g., sandbox SIDs),
                // so ToolPathGuard rightly rejects any child under %TEMP%. Place the test root
                // under the user profile (whose ancestors are trusted) with an explicit protected ACL.
                var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(profile) && Directory.Exists(profile))
                    baseDir = profile;
            }
        }

        var root = Path.Combine(baseDir, ".etlsql_xt_sec_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (OperatingSystem.IsWindows())
            ProtectWindowsDirectory(root);
        return root;
    }

    public void Dispose()
    {
        EnterprisePolicyRuntime.SetCurrent(EffectiveEnterprisePolicy.Standalone);
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    // ── XT04: Windows ancestor boundary ───────────────────────────────────────

    // Stock Windows lets Authenticated Users create folders in C:\ and Users write to
    // C:\ProgramData. Checking ancestors with the full write mask rejected every catalog on every
    // Windows host, so ancestors are held only to the rights that could replace the path.
    [WindowsFact]
    [Trait("Platform", "Windows")]
    [SupportedOSPlatform("windows")]
    public void XT04_WindowsAncestorMayAllowNewSiblingsButNotReplacement()
    {
        AssertWindowsAncestorRule();
    }

    [SupportedOSPlatform("windows")]
    private static void AssertWindowsAncestorRule()
    {
        static System.Security.AccessControl.DirectorySecurity Acl(System.Security.AccessControl.FileSystemRights othersRights)
        {
            var acl = new System.Security.AccessControl.DirectorySecurity();
            var system = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
            var others = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.AuthenticatedUserSid, null);
            acl.SetOwner(system);
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(system,
                System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(others,
                othersRights, System.Security.AccessControl.AccessControlType.Allow));
            return acl;
        }

        var createOnly = Acl(System.Security.AccessControl.FileSystemRights.CreateDirectories | System.Security.AccessControl.FileSystemRights.CreateFiles);
        OsToolCatalogProtector.VerifyWindowsBoundary(createOnly, @"C:\", ToolCatalogOwnershipMode.MachineAdministrator,
            allowTrustedInstaller: true, ancestorOnly: true);
        Assert.Throws<UnauthorizedAccessException>(() => OsToolCatalogProtector.VerifyWindowsBoundary(
            createOnly, @"C:\catalog", ToolCatalogOwnershipMode.MachineAdministrator, allowTrustedInstaller: true));

        foreach (var replace in new[]
                 {
                     System.Security.AccessControl.FileSystemRights.Delete,
                     System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
                     System.Security.AccessControl.FileSystemRights.ChangePermissions,
                     System.Security.AccessControl.FileSystemRights.TakeOwnership,
                 })
        {
            Assert.Throws<UnauthorizedAccessException>(() => OsToolCatalogProtector.VerifyWindowsBoundary(
                Acl(replace), @"C:\parent", ToolCatalogOwnershipMode.MachineAdministrator,
                allowTrustedInstaller: true, ancestorOnly: true));
        }
    }

    // ── XT01: LocalToolCatalogProvider containment ────────────────────────────

    [Theory]
    [InlineData("../outside")]
    [InlineData("..\\outside")]
    [InlineData("sub/tool")]
    [InlineData("sub\\tool")]
    [InlineData("C:\\temp\\evil")]
    [InlineData("C:evil")]
    [InlineData("/etc/passwd")]
    [InlineData("\\evil")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("foo..bar")]
    [InlineData("tool.disabled")]
    [InlineData("tool:stream")]
    [InlineData("tool\0bad")]
    public async Task XT01_LocalCatalogRejectsEscapeAliasesAcrossAllOperations(string alias)
    {
        var catalogDir = Path.Combine(_tempRoot, "catalog");
        var outsideDir = Path.Combine(_tempRoot, "outside");

        // Seed a valid encrypted tool definition OUTSIDE the catalog root.
        var outsideCatalog = new LocalToolCatalogProvider(outsideDir, ToolCatalogOwnershipMode.PersonalWorkstation);
        await outsideCatalog.StoreAsync(new ToolDefinition("outside", "CONTAINER",
            new Dictionary<string, string> { ["COMMAND"] = "test", ["IMAGE"] = "img@sha256:" + new string('a', 64) }, false));
        Assert.True(File.Exists(Path.Combine(outsideDir, "outside.json")));

        var catalog = new LocalToolCatalogProvider(catalogDir, ToolCatalogOwnershipMode.PersonalWorkstation);
        var def = new ToolDefinition(alias, "CONTAINER",
            new Dictionary<string, string> { ["COMMAND"] = "test", ["IMAGE"] = "img@sha256:" + new string('a', 64) }, false);

        await Assert.ThrowsAsync<ArgumentException>(() => catalog.StoreAsync(def));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.ResolveAsync(alias));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.GetDefinitionAsync(alias));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.DisableAsync(alias));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.EnableAsync(alias));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.DeleteAsync(alias));

        // Outside file remains completely untouched.
        Assert.True(File.Exists(Path.Combine(outsideDir, "outside.json")));
    }

    [Theory]
    [InlineData("relative/tools")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task XT01_LocalCatalogRequiresAbsoluteRoot(string root)
    {
        var catalog = new LocalToolCatalogProvider(root, ToolCatalogOwnershipMode.PersonalWorkstation);
        await Assert.ThrowsAnyAsync<Exception>(() => catalog.ResolveAsync("validtool"));
        await Assert.ThrowsAnyAsync<Exception>(() => catalog.ListAsync());
    }

    [WindowsFact]
    [Trait("Platform", "Windows")]
    public async Task XT01_LocalCatalogRejectsDirectoryLinkRoot()
    {
        var targetDir = Path.Combine(_tempRoot, "real_target");
        var junctionDir = Path.Combine(_tempRoot, "junction_catalog");
        Directory.CreateDirectory(targetDir);

        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionDir}\" \"{targetDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        Assert.NotNull(mklink);
        Assert.True(mklink!.WaitForExit(5000), "mklink /J timed out");
        Assert.Equal(0, mklink.ExitCode);
        Assert.True(Directory.Exists(junctionDir), "Expected junction directory to be created");

        try
        {
            var catalog = new LocalToolCatalogProvider(junctionDir, ToolCatalogOwnershipMode.PersonalWorkstation);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => catalog.ListAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => catalog.ResolveAsync("anytool"));
        }
        finally
        {
            try { Directory.Delete(junctionDir); } catch { }
        }
    }

    // ── XT02: EXECUTE TOOL honors WHAT_IF ────────────────────────────────────

    [Theory]
    [InlineData("CONTAINER")]
    [InlineData("EXECUTABLE")]
    public async Task XT02_ExecuteToolWhatIfHasZeroSideEffects(string toolType)
    {
        var exeDir = Path.Combine(_tempRoot, "safe_bin");
        Directory.CreateDirectory(exeDir);
        var protector = new OsToolCatalogProtector();
        protector.ProtectDirectory(exeDir, ToolCatalogOwnershipMode.PersonalWorkstation, null);
        var fakeExe = Path.Combine(exeDir, "safe_tool.exe");
        await File.WriteAllTextAsync(fakeExe, "stub");
        protector.ProtectFile(fakeExe, ToolCatalogOwnershipMode.PersonalWorkstation, null);

        var options = toolType == "CONTAINER"
            ? new Dictionary<string, string>
            {
                ["COMMAND"] = "run-report",
                ["IMAGE"] = "approved.io/report@sha256:" + new string('b', 64),
                ["CAPABILITIES"] = "NETWORK"
            }
            : new Dictionary<string, string>
            {
                ["COMMAND"] = fakeExe,
                ["CAPABILITIES"] = "NETWORK"
            };

        var catalog = new Mock<IToolCatalogProvider>();
        catalog.Setup(c => c.ResolveAsync("mytool", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDefinition("mytool", toolType, options, false));

        var ledger = new Mock<IOperationLedger>(MockBehavior.Strict);
        var tokenIssuer = new Mock<ICapabilityTokenIssuer>(MockBehavior.Strict);
        var factory = new RecordingProcessFactory();

        var context = new Mock<IExecutionContext>();
        context.SetupGet(c => c.IsWhatIf).Returns(true);
        context.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
        context.SetupGet(c => c.Connections).Returns(new Dictionary<string, IDataSource>());
        context.SetupGet(c => c.Ledger).Returns(ledger.Object);

        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object, catalog.Object,
            new ConfigurationBuilder().Build(), tokenIssuer.Object, factory);

        var tempFoldersBefore = Directory.GetDirectories(Path.GetTempPath(), "etlsql_tool_*").ToHashSet(StringComparer.OrdinalIgnoreCase);

        await handler.Execute(new ExecuteToolStatement("mytool"), context.Object);

        Assert.Empty(factory.StartedCommands);
        ledger.VerifyNoOtherCalls();
        tokenIssuer.VerifyNoOtherCalls();

        var tempFoldersAfter = Directory.GetDirectories(Path.GetTempPath(), "etlsql_tool_*");
        Assert.Equal(tempFoldersBefore.Count, tempFoldersAfter.Length);
    }

    [Fact]
    public async Task SavedJobApprovalDoesNotAuthorizeToolsFromNestedCode()
    {
        var catalog = new Mock<IToolCatalogProvider>(MockBehavior.Strict);
        var context = new Mock<IExecutionContext>();
        context.SetupGet(c => c.CurrentRecursiveDepth).Returns(1);
        context.SetupGet(c => c.ExecutionIdentity).Returns(new ExecutionIdentity
        {
            EffectiveUser = "user:job-owner",
            RealUser = "user:job-owner",
            TenantId = "tenant-a",
            IsAdmin = false,
            ToolPrincipal = new("tenant-a", ToolPrincipalKind.User, "job-owner", [], true,
                ApprovedSavedScriptOnly: true)
        });
        var processFactory = new RecordingProcessFactory();
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object, catalog.Object,
            processFactory: processFactory);

        var exception = await Assert.ThrowsAsync<ExecutionException>(
            () => handler.Execute(new ExecuteToolStatement("nested_tool"), context.Object));
        Assert.Contains("top-level script", exception.Message);
        catalog.VerifyNoOtherCalls();
        Assert.Empty(processFactory.StartedCommands);
    }

    [Fact]
    public async Task XT02_EvaluatorWhatIfSuppressesExecuteToolViaDi()
    {
        var toolCatalogDir = Path.Combine(_tempRoot, "eval_catalog");
        var provider = new LocalToolCatalogProvider(toolCatalogDir, ToolCatalogOwnershipMode.PersonalWorkstation);
        await provider.StoreAsync(new ToolDefinition("sample_container", "CONTAINER",
            new Dictionary<string, string>
            {
                ["COMMAND"] = "echo",
                ["IMAGE"] = "alpine@sha256:" + new string('c', 64),
                ["ARGS"] = "--msg {TEXT}"
            }, false));

        await using var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(new Dictionary<string, string?>
        {
            ["Governance:Tools:Provider"] = "LOCAL",
            ["Governance:Tools:LocalRoot"] = toolCatalogDir,
            ["Governance:Tools:OwnershipMode"] = nameof(ToolCatalogOwnershipMode.PersonalWorkstation)
        });
        var evaluator = sp.GetRequiredService<Evaluator>();
        var script = new Parser(new Lexer("SET WHAT_IF ON; EXECUTE TOOL 'sample_container' WITH (TEXT = 'hello');").Tokenize()).Parse();
        await evaluator.Evaluate(script);
    }

    // ── XT03: Docker approval across all launch & reuse paths ─────────────────

    [Fact]
    public void XT03_EnrolledEmptyAllowlistAndRevocationAndUntrustedRegistryAreDenied()
    {
        // Enrolled with NO Security:AllowedDockerImages must fail closed.
        var emptyEnrolled = CreateEnrolledPolicy([]);
        EnterprisePolicyRuntime.SetCurrent(emptyEnrolled);
        var ctx = new Mock<IExecutionContext>();
        ctx.SetupGet(c => c.ExecutionPolicy).Returns(
            ExecutionPolicySnapshot.Capture(emptyEnrolled, "alice", ScriptExecutionMode.Batch, "h1"));

        Assert.Throws<OperationPolicyDeniedException>(() =>
            ProcessPolicyRules.EnforceDockerImage(ctx.Object, "postgres:15"));

        // Enrolled approving official 'postgres', then test untrusted registry hosting same repo name.
        var approved = CreateEnrolledPolicy(["postgres"]);
        EnterprisePolicyRuntime.SetCurrent(approved);
        Assert.Null(Record.Exception(() => ProcessPolicyRules.EnforceDockerImage(ctx.Object, "postgres:15-alpine")));
        Assert.Null(Record.Exception(() => ProcessPolicyRules.EnforceDockerImage(ctx.Object, "postgres@sha256:" + new string('1', 64))));
        Assert.Throws<OperationPolicyDeniedException>(() =>
            ProcessPolicyRules.EnforceDockerImage(ctx.Object, "evil.registry.example/postgres:15-alpine"));

        // Policy revoked -> EnforceDockerImage denies even the previously approved image.
        EnterprisePolicyRuntime.SetCurrent(CreateEnrolledPolicy([]));
        Assert.Throws<OperationPolicyDeniedException>(() =>
            ProcessPolicyRules.EnforceDockerImage(ctx.Object, "postgres:15-alpine"));
    }

    [Fact]
    public async Task XT03_DockerResumeReevaluatesPolicyAndFailsAfterRevocation()
    {
        var approved = CreateEnrolledPolicy(["postgres:15-alpine"]);
        EnterprisePolicyRuntime.SetCurrent(approved);

        var docker = new Mock<IDockerManager>();
        docker.Setup(d => d.GetLastAlias(It.IsAny<string>())).Returns("db");
        docker.Setup(d => d.GetState(It.IsAny<string>()))
            .Returns(new Dictionary<string, string> { ["db"] = "Host=localhost;Port=5432;" });
        docker.Setup(d => d.GetImageName(It.IsAny<string>(), "db")).Returns("postgres:15-alpine");

        var context = new Mock<IExecutionContext>();
        context.SetupGet(c => c.DockerManager).Returns(docker.Object);
        context.SetupGet(c => c.ExecutionPolicy).Returns(
            ExecutionPolicySnapshot.Capture(approved, "alice", ScriptExecutionMode.Batch, "h1"));
        context.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);

        var handler = new DockerActionStatementHandler(new Mock<ILogger>().Object);
        var resumeStmt = new DockerActionStatement(DockerAction.Resume, "db", DockerTargetMode.Single);

        // Initially allowed.
        await handler.Execute(resumeStmt, context.Object);
        docker.Verify(d => d.ResumeContainer(It.IsAny<string>(), "db", It.IsAny<CancellationToken>()), Times.Once);

        // Policy revoked between pause and resume -> ResumeContainer must never be called again.
        EnterprisePolicyRuntime.SetCurrent(CreateEnrolledPolicy([]));
        await Assert.ThrowsAsync<OperationPolicyDeniedException>(() => handler.Execute(resumeStmt, context.Object));
        docker.Verify(d => d.ResumeContainer(It.IsAny<string>(), "db", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void XT03_PinnedDigestRequirementEnforcedAndBadDigestRejected()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Governance:Docker:AllowedImages:0"] = "postgres",
                ["Governance:Docker:RequirePinnedDigest"] = "true"
            })
            .Build();

        var ctx = new Mock<IExecutionContext>();
        ctx.SetupGet(c => c.ExecutionPolicy).Returns(
            ExecutionPolicySnapshot.Capture(EffectiveEnterprisePolicy.Standalone, "op", ScriptExecutionMode.Batch, "h"));

        Assert.Throws<ExecutionException>(() => ProcessPolicyRules.EnforceDockerImage(ctx.Object, "postgres:15", config));
        Assert.Throws<ExecutionException>(() => ProcessPolicyRules.EnforceDockerImage(ctx.Object, "postgres@sha256:nothex", config));
        Assert.Null(Record.Exception(() =>
            ProcessPolicyRules.EnforceDockerImage(ctx.Object, "postgres:15@sha256:" + new string('a', 64), config)));
    }

    [Fact]
    public async Task XT03_ContainerToolIsCheckedAgainstEnrolledEnterprisePolicy()
    {
        var digestImage = "unapproved.io/tool@sha256:" + new string('d', 64);
        var catalog = new Mock<IToolCatalogProvider>();
        catalog.Setup(c => c.ResolveAsync("t", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDefinition("t", "CONTAINER", new Dictionary<string, string>
            {
                ["COMMAND"] = "run",
                ["IMAGE"] = digestImage
            }, false));

        var policy = CreateEnrolledPolicy(["approved.io/*"]);
        EnterprisePolicyRuntime.SetCurrent(policy);

        var ctx = new Mock<IExecutionContext>();
        ctx.SetupGet(c => c.ExecutionPolicy).Returns(
            ExecutionPolicySnapshot.Capture(policy, "alice", ScriptExecutionMode.Batch, "h"));
        ctx.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);

        var factory = new RecordingProcessFactory();
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object, catalog.Object,
            new ConfigurationBuilder().Build(), processFactory: factory);

        await Assert.ThrowsAsync<OperationPolicyDeniedException>(() => handler.Execute(new ExecuteToolStatement("t"), ctx.Object));
        Assert.Empty(factory.StartedCommands);
    }

    // ── XT04: Admin ownership & deterministic native executable lookup ─────────

    [Fact]
    public async Task XT04_ToolAdminServiceRequiresElevationForMachineMutations()
    {
        var catDir = Path.Combine(_tempRoot, "admin_cat");
        var writableCatalog = new Mock<IWritableToolCatalogProvider>(MockBehavior.Strict);
        var logger = new Mock<ILogger>();
        var ctx = new CliContext
        {
            Command = "admin-machine-tool-set",
            ToolName = "mytool",
            ToolType = "CONTAINER",
            ToolOptions = [$"COMMAND=run", $"IMAGE=img@sha256:{new string('e', 64)}"]
        };

        var deniedExit = await ToolAdminService.ExecuteAsync(
            "admin-machine-tool-set", ctx, writableCatalog.Object, logger.Object, CancellationToken.None, isElevated: () => false);
        Assert.Equal(1, deniedExit);
        writableCatalog.VerifyNoOtherCalls();

        var deleteDenied = await ToolAdminService.ExecuteAsync(
            "admin-machine-tool-delete", ctx, writableCatalog.Object, logger.Object, CancellationToken.None, isElevated: () => false);
        Assert.Equal(1, deleteDenied);
        writableCatalog.VerifyNoOtherCalls();

        ctx.ToolGrantTenant = "tenant-a";
        ctx.GrantPrincipalKind = "GROUP";
        ctx.GrantPrincipalId = "finance-id";
        var grant = new ToolUseGrant("tenant-a", ToolPrincipalKind.Group, "finance-id");
        var grantDenied = await ToolAdminService.ExecuteAsync(
            "admin-machine-tool-grant", ctx, writableCatalog.Object, logger.Object, CancellationToken.None, isElevated: () => false);
        Assert.Equal(1, grantDenied);
        writableCatalog.VerifyNoOtherCalls();

        writableCatalog.Setup(w => w.SetUseGrantAsync("mytool", grant, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        writableCatalog.Setup(w => w.SetUseGrantAsync("mytool", grant, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        Assert.Equal(0, await ToolAdminService.ExecuteAsync("admin-machine-tool-grant", ctx,
            writableCatalog.Object, logger.Object, CancellationToken.None, isElevated: () => true));
        Assert.Equal(0, await ToolAdminService.ExecuteAsync("admin-machine-tool-revoke", ctx,
            writableCatalog.Object, logger.Object, CancellationToken.None, isElevated: () => true));
        writableCatalog.Verify(w => w.SetUseGrantAsync("mytool", grant, true, It.IsAny<CancellationToken>()), Times.Once);
        writableCatalog.Verify(w => w.SetUseGrantAsync("mytool", grant, false, It.IsAny<CancellationToken>()), Times.Once);

        // Explicit elevation succeeds and delegates store cleanly.
        writableCatalog.Setup(w => w.StoreAsync(It.IsAny<ToolDefinition>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var allowedExit = await ToolAdminService.ExecuteAsync(
            "admin-machine-tool-set", ctx, writableCatalog.Object, logger.Object, CancellationToken.None, isElevated: () => true);
        Assert.Equal(0, allowedExit);
        writableCatalog.Verify(w => w.StoreAsync(It.Is<ToolDefinition>(d => d.Name == "mytool"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task XT04_MachineAdministratorCatalogRejectsUserOwnedRootAndNonOwnerWritableAcls()
    {
        // On a normal non-admin test run, MachineAdministrator mode must refuse user-owned catalog roots
        // instead of silently inheriting current-user permissions.
        if (!AdministrativePrivilege.IsElevated())
        {
            var unprivilegedDir = Path.Combine(_tempRoot, "unpriv_cat");
            Directory.CreateDirectory(unprivilegedDir);
            var machineCatalog = new LocalToolCatalogProvider(unprivilegedDir); // defaults to MachineAdministrator
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => machineCatalog.ListAsync());
        }

        // PersonalWorkstation is explicit and still rejects shared/Users/world-writable directories.
        var sharedDir = Path.Combine(_tempRoot, "shared_cat");
        Directory.CreateDirectory(sharedDir);
        if (OperatingSystem.IsWindows())
            GrantWindowsUsersWrite(sharedDir);
        else
            File.SetUnixFileMode(sharedDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);

        var personalCatalog = new LocalToolCatalogProvider(sharedDir, ToolCatalogOwnershipMode.PersonalWorkstation);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => personalCatalog.ListAsync());
    }

    [Theory]
    [InlineData("python")]
    [InlineData("cmd.exe")]
    [InlineData("./relative.sh")]
    [InlineData("..\\relative.exe")]
    [InlineData("\\\\untrusted-server\\share\\tool.exe")]
    public async Task XT04_NativeCommandRejectsPathDependentAndUncLookups(string command)
    {
        var catDir = Path.Combine(_tempRoot, "native_cat");
        var cat = new LocalToolCatalogProvider(catDir, ToolCatalogOwnershipMode.PersonalWorkstation);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            cat.StoreAsync(new ToolDefinition("bad_native", "EXECUTABLE",
                new Dictionary<string, string> { ["COMMAND"] = command }, false)));

        var mockCat = new Mock<IToolCatalogProvider>();
        mockCat.Setup(c => c.ResolveAsync("bad_native", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDefinition("bad_native", "EXECUTABLE",
                new Dictionary<string, string> { ["COMMAND"] = command }, false));

        var ctx = new Mock<IExecutionContext>();
        ctx.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
        ctx.SetupGet(c => c.Connections).Returns(new Dictionary<string, IDataSource>());

        var factory = new RecordingProcessFactory();
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object, mockCat.Object,
            new ConfigurationBuilder().Build(), processFactory: factory);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.Execute(new ExecuteToolStatement("bad_native"), ctx.Object));
        Assert.Empty(factory.StartedCommands);
    }

    // ── XT05: Parameter roles & safe BuildArguments ──────────────────────────

    [Fact]
    public void XT05_BuildArgumentsPerformsSinglePassWithoutPlaceholderReexpansion()
    {
        var args = ExecuteToolStatementHandler.BuildArguments(
            "--first {A} --second {B} {EMPTY}",
            new Dictionary<string, string>
            {
                ["A"] = "{B}",
                ["B"] = "--exec evil",
                ["EMPTY"] = ""
            });

        Assert.Equal(["--first", "{B}", "--second", "--exec evil"], args);
    }

    [Theory]
    [InlineData("--exec=evil")]
    [InlineData("-e")]
    [InlineData("/c")]
    public void XT05_ValidateAndBuildRejectsOptionShapedValuesWhileAllowingNegativesAndPaths(string maliciousFlag)
    {
        var toolDir = Path.Combine(_tempRoot, "bin");
        Directory.CreateDirectory(toolDir);
        var binPath = Path.Combine(toolDir, "data_proc.exe");
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object);
        var def = new ToolDefinition("data_proc", "EXECUTABLE", new Dictionary<string, string>
        {
            ["COMMAND"] = binPath,
            ["ARGS"] = "--offset {NUM} --input {FILE}",
            ["PARAM_ROLES"] = "NUM=NUMBER;FILE=PATH",
            ["SUPPORTS_END_OF_OPTIONS"] = "true"
        }, false);

        // Option-shaped parameter rejected.
        Assert.Throws<ExecutionException>(() => handler.ValidateAndBuildArguments(
            def, binPath, def.Options["ARGS"],
            new Dictionary<string, string> { ["NUM"] = "-42", ["FILE"] = maliciousFlag }));

        // Negative numbers and valid paths pass cleanly.
        var okArgs = handler.ValidateAndBuildArguments(
            def, binPath, "--offset {NUM} {FILE}",
            new Dictionary<string, string> { ["NUM"] = "-3.14", ["FILE"] = "/data/input.csv" });
        Assert.Equal(["--offset", "-3.14", "--", "/data/input.csv"], okArgs);
    }

    [Fact]
    public void XT05_InterpreterToolsBlockCodeSwitchesAndCallerScriptSubstitutionsUnlessAuthorized()
    {
        var pyPath = OperatingSystem.IsWindows() ? @"C:\Python\python3.exe" : "/usr/bin/python3";
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object);

        var codeSwitchDef = new ToolDefinition("py_eval", "EXECUTABLE", new Dictionary<string, string>
        {
            ["COMMAND"] = pyPath,
            ["ARGS"] = "-c {CODE}"
        }, false);

        Assert.Throws<ExecutionException>(() => handler.ValidateAndBuildArguments(
            codeSwitchDef, pyPath, "-c {CODE}", new Dictionary<string, string> { ["CODE"] = "import os" }));

        var scriptSubDef = new ToolDefinition("py_script", "EXECUTABLE", new Dictionary<string, string>
        {
            ["COMMAND"] = pyPath,
            ["ARGS"] = "{SCRIPT}"
        }, false);

        Assert.Throws<ExecutionException>(() => handler.ValidateAndBuildArguments(
            scriptSubDef, pyPath, "{SCRIPT}", new Dictionary<string, string> { ["SCRIPT"] = "/tmp/pwn.py" }));

        // Fixed approved script followed by bounded data argument succeeds cleanly.
        var fixedScriptPath = Path.Combine(_tempRoot, "approved.py");
        var fixedScriptDef = new ToolDefinition("py_fixed", "EXECUTABLE", new Dictionary<string, string>
        {
            ["COMMAND"] = pyPath,
            ["ARGS"] = $"{fixedScriptPath} --format {{FMT}} {{INFILE}}",
            ["PARAM_ROLES"] = "FMT=ENUM(json,csv);INFILE=PATH",
            ["SUPPORTS_END_OF_OPTIONS"] = "true"
        }, false);

        var built = handler.ValidateAndBuildArguments(
            fixedScriptDef, pyPath, fixedScriptDef.Options["ARGS"],
            new Dictionary<string, string> { ["FMT"] = "csv", ["INFILE"] = @"C:\work\data.csv" });
        Assert.Equal([fixedScriptPath, "--format", "csv", "--", @"C:\work\data.csv"], built);
    }

    // Windows PowerShell and cmd take '/'-prefixed switches of any length, and PowerShell runs its
    // first positional argument as a command, so a long '/' switch is not a fixed script.
    [Theory]
    [InlineData("powershell", "/NoProfile {CODE}")]
    [InlineData("powershell", "/NoProfile /NonInteractive {CODE}")]
    [InlineData("powershell", "/Command {CODE}")]
    [InlineData("cmd", "/V:ON {CODE}")]
    [InlineData("pwsh", "/nologo {CODE}")]
    public void XT05_LongSlashSwitchesDoNotCountAsAFixedScript(string exe, string args)
    {
        var command = OperatingSystem.IsWindows() ? $@"C:\Tools\{exe}.exe" : $"/usr/bin/{exe}";
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object);
        var def = new ToolDefinition("slash_switch", "EXECUTABLE", new Dictionary<string, string>
        {
            ["COMMAND"] = command,
            ["ARGS"] = args
        }, false);

        var ex = Assert.Throws<ExecutionException>(() => handler.ValidateAndBuildArguments(
            def, command, args, new Dictionary<string, string> { ["CODE"] = "Remove-Item -Recurse C:\\" }));
        Assert.Contains("ALLOW_CALLER_CODE_ARGS", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void XT05_AbsoluteUnixScriptPathCountsAsAFixedScript()
    {
        const string command = "/usr/bin/python3";
        const string args = "/opt/etlsql/tools/report.py {INFILE}";
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object);
        var def = new ToolDefinition("py_abs", "EXECUTABLE", new Dictionary<string, string>
        {
            ["COMMAND"] = command,
            ["ARGS"] = args
        }, false);

        var built = handler.ValidateAndBuildArguments(
            def, command, args, new Dictionary<string, string> { ["INFILE"] = "data.csv" });
        Assert.Equal(["/opt/etlsql/tools/report.py", "data.csv"], built);
    }

    // ── XT06: Container resource limits & isolation profile checks ────────────

    [Fact]
    public async Task XT06_ContainerToolsEmitResourceCeilingsAndRejectOverBudgetOrUnenforcedProfiles()
    {
        var catalog = new Mock<IToolCatalogProvider>();
        catalog.Setup(c => c.ResolveAsync("bounded", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDefinition("bounded", "CONTAINER", new Dictionary<string, string>
            {
                ["COMMAND"] = "worker",
                ["IMAGE"] = "approved.io/worker@sha256:" + new string('f', 64),
                ["MEMORY_MB"] = "256",
                ["CPUS"] = "0.5",
                ["PIDS_LIMIT"] = "64"
            }, false));

        var factory = new RecordingProcessFactory();
        var ctx = new Mock<IExecutionContext>();
        ctx.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
        ctx.SetupGet(c => c.Connections).Returns(new Dictionary<string, IDataSource>());

        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object, catalog.Object,
            new ConfigurationBuilder().Build(), processFactory: factory);

        await handler.Execute(new ExecuteToolStatement("bounded"), ctx.Object);

        var runArgs = factory.StartedCommands[0].ArgumentList;
        AssertArgumentPair(runArgs, "--cpus", "0.5");
        AssertArgumentPair(runArgs, "--memory", "256m");
        AssertArgumentPair(runArgs, "--memory-swap", "256m");
        AssertArgumentPair(runArgs, "--pids-limit", "64");

        // Reject tool requesting HardenedShared when no hardened OCI runtime is configured.
        catalog.Setup(c => c.ResolveAsync("claimed_hardened", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDefinition("claimed_hardened", "CONTAINER", new Dictionary<string, string>
            {
                ["COMMAND"] = "worker",
                ["IMAGE"] = "approved.io/worker@sha256:" + new string('f', 64),
                ["ISOLATION_PROFILE"] = "HardenedShared"
            }, false));
        await Assert.ThrowsAsync<ExecutionException>(() =>
            handler.Execute(new ExecuteToolStatement("claimed_hardened"), ctx.Object));

        // Reject native EXECUTABLE tool claiming container/hostile isolation or running in tenant scope.
        var nativeExe = Path.Combine(_tempRoot, "native.exe");
        catalog.Setup(c => c.ResolveAsync("native_claimed", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDefinition("native_claimed", "EXECUTABLE", new Dictionary<string, string>
            {
                ["COMMAND"] = nativeExe,
                ["ISOLATION_PROFILE"] = "HardenedShared"
            }, false));
        await Assert.ThrowsAsync<ExecutionException>(() =>
            handler.Execute(new ExecuteToolStatement("native_claimed"), ctx.Object));

        catalog.Setup(c => c.ResolveAsync("native_plain", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDefinition("native_plain", "EXECUTABLE", new Dictionary<string, string>
            {
                ["COMMAND"] = nativeExe
            }, false));
        ctx.SetupGet(c => c.ExecutionIdentity).Returns(new ExecutionIdentity
        {
            EffectiveUser = "bob",
            RealUser = "bob",
            IsAdmin = false,
            TenantId = "tenant-a"
        });
        await Assert.ThrowsAsync<ExecutionException>(() =>
            handler.Execute(new ExecuteToolStatement("native_plain"), ctx.Object));
    }

    [Theory]
    [InlineData("runc")]
    [InlineData("RUNC")]
    [InlineData("io.containerd.runc.v2")]
    [InlineData("crun")]
    [InlineData("runsc-but-not-really")]
    [Trait("CompatBreak", "0.24")]
    public async Task XT06_HardenedToolProfileRefusesARuntimeOutsideTheGVisorKataAllowlist(string runtime)
    {
        var (handler, ctx, factory) = HardenedProfileTool(runtime);

        var ex = await Assert.ThrowsAsync<ExecutionException>(() =>
            handler.Execute(new ExecuteToolStatement("hardened_tool"), ctx.Object));

        Assert.Contains("not an allowlisted gVisor or Kata runtime", ex.Message, StringComparison.Ordinal);
        Assert.Empty(factory.StartedCommands);
    }

    [Theory]
    [InlineData("runsc")]
    [InlineData(" io.containerd.runsc.v1 ")]
    [InlineData("kata-qemu")]
    public async Task XT06_HardenedToolProfileRunsOnAnAllowlistedRuntime(string runtime)
    {
        var (handler, ctx, factory) = HardenedProfileTool(runtime);

        await handler.Execute(new ExecuteToolStatement("hardened_tool"), ctx.Object);

        AssertArgumentPair(factory.StartedCommands[0].ArgumentList, "--runtime", runtime.Trim());
    }

    [Fact]
    public void HardenedOciRuntimesAllowOnlyGVisorAndKata()
    {
        Assert.True(HardenedOciRuntimes.IsAllowed("runsc"));
        Assert.True(HardenedOciRuntimes.IsAllowed("io.containerd.kata.v2"));
        Assert.False(HardenedOciRuntimes.IsAllowed("runc"));
        Assert.False(HardenedOciRuntimes.IsAllowed(""));
        Assert.False(HardenedOciRuntimes.IsAllowed(null));
        Assert.DoesNotContain(HardenedOciRuntimes.Names, name => name.Contains("runc", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("runsc", StringComparison.OrdinalIgnoreCase));
    }

    private static (ExecuteToolStatementHandler Handler, Mock<IExecutionContext> Context, RecordingProcessFactory Factory)
        HardenedProfileTool(string configuredRuntime)
    {
        var catalog = new Mock<IToolCatalogProvider>();
        catalog.Setup(c => c.ResolveAsync("hardened_tool", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDefinition("hardened_tool", "CONTAINER", new Dictionary<string, string>
            {
                ["COMMAND"] = "worker",
                ["IMAGE"] = "approved.io/worker@sha256:" + new string('f', 64),
                ["ISOLATION_PROFILE"] = "Hardened"
            }, false));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tools:Limits:HardenedContainerRuntime"] = configuredRuntime
            })
            .Build();
        var factory = new RecordingProcessFactory();
        var ctx = new Mock<IExecutionContext>();
        ctx.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
        ctx.SetupGet(c => c.Connections).Returns(new Dictionary<string, IDataSource>());
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object, catalog.Object, config, processFactory: factory);
        return (handler, ctx, factory);
    }

    private static EffectiveEnterprisePolicy CreateEnrolledPolicy(string[] allowedDockerImages)
    {
        var document = new OrganizationPolicyDocument
        {
            Process = new ProcessPolicySection { AllowedDockerImages = allowedDockerImages }
        };
        return new EffectiveEnterprisePolicy(
            true,
            true,
            "Live",
            "v1",
            "test-hash",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1),
            DateTimeOffset.UtcNow,
            document,
            EnterprisePolicyConfiguration.Flatten(document.ToPolicyValues()));
    }

    private static void AssertArgumentPair(IList<string> args, string flag, string expectedValue)
    {
        var idx = args.IndexOf(flag);
        Assert.True(idx >= 0 && idx + 1 < args.Count, $"Expected flag '{flag}' in [{string.Join(", ", args)}]");
        Assert.Equal(expectedValue, args[idx + 1]);
    }

    [SupportedOSPlatform("windows")]
    private static void ProtectWindowsDirectory(string directory)
    {
        var info = new DirectoryInfo(directory);
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User != null)
        {
            sec.AddAccessRule(new FileSystemAccessRule(
                identity.User,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        info.SetAccessControl(sec);
    }

    [SupportedOSPlatform("windows")]
    private static void GrantWindowsUsersWrite(string directory)
    {
        var info = new DirectoryInfo(directory);
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (identity.User != null)
            {
                sec.AddAccessRule(new FileSystemAccessRule(
                    identity.User,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }
        }
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(sec);
    }

    // ── XT09: Separate working directory, approved assets and disposable scratch ──

    [Fact]
    public void XT09_ArgumentTemplateQuoting_PreservesPathsWithSpacesAndRejectsUnclosedQuotes()
    {
        var toolDef = new ToolDefinition(
            "PyTool",
            "EXECUTABLE",
            new Dictionary<string, string> { ["PARAM_ROLES"] = "batch=NUMBER;file=PATH" },
            Disabled: false);

        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object);

        var winArgs = handler.ValidateAndBuildArguments(
            toolDef,
            @"C:\Program Files\Python312\python.exe",
            "\"C:\\Program Files\\My Tools\\transform.py\" --batch-size {batch} --input {file}",
            new Dictionary<string, string>
            {
                ["batch"] = "250",
                ["file"] = @"C:\Data Files\orders 2026.csv"
            });

        Assert.Equal(
            [
                @"C:\Program Files\My Tools\transform.py",
                "--batch-size",
                "250",
                "--input",
                @"C:\Data Files\orders 2026.csv"
            ],
            winArgs);

        var unixArgs = handler.ValidateAndBuildArguments(
            toolDef,
            "/usr/bin/python3",
            "'/opt/my tools/run.py' --batch-size {batch}",
            new Dictionary<string, string> { ["batch"] = "10" });

        Assert.Equal(["/opt/my tools/run.py", "--batch-size", "10"], unixArgs);

        var unclosed = Assert.Throws<ExecutionException>(() =>
            ExecuteToolStatementHandler.BuildArguments("\"C:\\Program Files\\unclosed.py --x", new Dictionary<string, string>()));
        Assert.Contains("unclosed", unclosed.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task XT09_WorkingDirAndRelativeScriptValidation_EnforcesBoundaries()
    {
        var approvedDir = Path.Combine(_tempRoot, "approved assets with spaces");
        var scriptsDir = Path.Combine(approvedDir, "scripts");
        Directory.CreateDirectory(scriptsDir);
        var scriptFile = Path.Combine(scriptsDir, "transform.py");
        await File.WriteAllTextAsync(scriptFile, "print('ok')");

        // Relative and UNC WORKING_DIR must be rejected.
        Assert.Throws<InvalidOperationException>(() =>
            ToolPathGuard.ValidateNativeDirectoryPath("relative/dir", ToolCatalogOwnershipMode.PersonalWorkstation));
        Assert.Throws<InvalidOperationException>(() =>
            ToolPathGuard.ValidateNativeDirectoryPath(@"\\server\share\tools", ToolCatalogOwnershipMode.PersonalWorkstation));

        // Relative SCRIPT_PATH without WORKING_DIR must be rejected.
        Assert.Throws<InvalidOperationException>(() =>
            ToolPathGuard.ValidateNativeScriptPath("scripts/transform.py", null, ToolCatalogOwnershipMode.PersonalWorkstation));

        // Relative SCRIPT_PATH escaping WORKING_DIR must be rejected.
        Assert.Throws<UnauthorizedAccessException>(() =>
            ToolPathGuard.ValidateNativeScriptPath("../escape.py", approvedDir, ToolCatalogOwnershipMode.PersonalWorkstation));

        // Valid WORKING_DIR and contained relative SCRIPT_PATH succeed.
        var validatedDir = ToolPathGuard.ValidateNativeDirectoryPath(
            approvedDir, ToolCatalogOwnershipMode.PersonalWorkstation, requireExists: true, verifyWriteBoundary: true);
        var resolvedScript = ToolPathGuard.ValidateNativeScriptPath(
            Path.Combine("scripts", "transform.py"), validatedDir, ToolCatalogOwnershipMode.PersonalWorkstation, requireExists: true, verifyWriteBoundary: true);

        Assert.Equal(Path.GetFullPath(approvedDir), validatedDir);
        Assert.Equal(Path.GetFullPath(scriptFile), resolvedScript);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    public async Task XT09_NativeTool_SuccessTimeoutCancellation_HonorsWorkingDirAndCleansOnlyScratch(string mode)
    {
        var approvedDir = Path.Combine(_tempRoot, "approved workdir " + mode);
        var scriptsDir = Path.Combine(approvedDir, "sub dir");
        Directory.CreateDirectory(scriptsDir);
        var approvedAsset = Path.Combine(scriptsDir, "mask tool.py");
        await File.WriteAllTextAsync(approvedAsset, "# approved asset");

        var fakeBin = Path.Combine(_tempRoot, OperatingSystem.IsWindows() ? "tool.exe" : "tool");
        await File.WriteAllTextAsync(fakeBin, "binary");

        var catalogRoot = Path.Combine(_tempRoot, "catalog_" + mode);
        var catalog = new LocalToolCatalogProvider(
            catalogRoot,
            ToolCatalogOwnershipMode.PersonalWorkstation,
            new OsToolCatalogProtector(),
            validateOwnership: true);

        await catalog.StoreAsync(new ToolDefinition(
            "CleanRunner",
            "EXECUTABLE",
            new Dictionary<string, string>
            {
                ["COMMAND"] = fakeBin,
                ["WORKING_DIR"] = approvedDir,
                ["SCRIPT_PATH"] = Path.Combine("sub dir", "mask tool.py"),
                ["ARGS"] = "\"sub dir/mask tool.py\" --tag {tag}",
                ["TIMEOUT"] = "1"
            },
            Disabled: false));

        var factory = new LifecycleToolProcessFactory(mode);
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object, catalog, processFactory: factory);

        using var cts = new CancellationTokenSource();
        var ctx = new Mock<IExecutionContext>();
        ctx.SetupGet(c => c.CancellationToken).Returns(cts.Token);
        ctx.SetupGet(c => c.IsWhatIf).Returns(false);
        ctx.SetupGet(c => c.Connections).Returns(new Dictionary<string, IDataSource>());

        var stmt = new ExecuteToolStatement("CleanRunner", null, null, null, null);

        if (mode == "cancel")
        {
            factory.OnStarted = () => cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => handler.Execute(stmt, ctx.Object));
        }
        else if (mode == "timeout")
        {
            var ex = await Assert.ThrowsAsync<ExecutionException>(() => handler.Execute(stmt, ctx.Object));
            Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            await handler.Execute(stmt, ctx.Object);
        }

        Assert.NotNull(factory.CapturedStartInfo);
        Assert.Equal(Path.GetFullPath(approvedDir), factory.CapturedStartInfo!.WorkingDirectory);
        Assert.Equal(["sub dir/mask tool.py", "--tag", "{tag}"], factory.CapturedStartInfo.ArgumentList.ToList());

        var scratchDir = factory.CapturedStartInfo.EnvironmentVariables["ETLSQL_SCRATCH_DIR"];
        Assert.False(string.IsNullOrWhiteSpace(scratchDir));
        Assert.NotEqual(Path.GetFullPath(approvedDir), Path.GetFullPath(scratchDir!));
        Assert.Equal(scratchDir, factory.CapturedStartInfo.EnvironmentVariables["TMP"]);
        Assert.Equal(scratchDir, factory.CapturedStartInfo.EnvironmentVariables["TEMP"]);
        Assert.Equal(scratchDir, factory.CapturedStartInfo.EnvironmentVariables["TMPDIR"]);
        Assert.True(factory.ScratchExistedDuringRun, "Disposable scratch directory must exist while the tool runs.");
        Assert.False(Directory.Exists(scratchDir), $"Disposable scratch directory must be removed on {mode}.");

        // Approved WORKING_DIR and its assets must NEVER be deleted.
        Assert.True(Directory.Exists(approvedDir), $"Approved WORKING_DIR must remain intact on {mode}.");
        Assert.True(File.Exists(approvedAsset), $"Approved asset inside WORKING_DIR must remain intact on {mode}.");
    }

    [Fact]
    public async Task XT09_NativeTool_WithoutWorkingDir_UsesAndCleansUpDisposableScratch()
    {
        var fakeBin = Path.Combine(_tempRoot, OperatingSystem.IsWindows() ? "noscratch.exe" : "noscratch");
        await File.WriteAllTextAsync(fakeBin, "binary");

        var catalogRoot = Path.Combine(_tempRoot, "catalog_default_wd");
        var catalog = new LocalToolCatalogProvider(
            catalogRoot,
            ToolCatalogOwnershipMode.PersonalWorkstation,
            new OsToolCatalogProtector(),
            validateOwnership: true);

        await catalog.StoreAsync(new ToolDefinition(
            "ScratchDefault",
            "EXECUTABLE",
            new Dictionary<string, string> { ["COMMAND"] = fakeBin },
            Disabled: false));

        var factory = new LifecycleToolProcessFactory("success");
        var handler = new ExecuteToolStatementHandler(new Mock<ILogger>().Object, catalog, processFactory: factory);

        var ctx = new Mock<IExecutionContext>();
        ctx.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
        ctx.SetupGet(c => c.IsWhatIf).Returns(false);
        ctx.SetupGet(c => c.Connections).Returns(new Dictionary<string, IDataSource>());

        await handler.Execute(new ExecuteToolStatement("ScratchDefault", null, null, null, null), ctx.Object);

        Assert.NotNull(factory.CapturedStartInfo);
        var scratchDir = factory.CapturedStartInfo!.EnvironmentVariables["ETLSQL_SCRATCH_DIR"];
        Assert.False(string.IsNullOrWhiteSpace(scratchDir));
        Assert.Equal(scratchDir, factory.CapturedStartInfo.WorkingDirectory);
        Assert.True(factory.ScratchExistedDuringRun);
        Assert.False(Directory.Exists(scratchDir));
    }

    private sealed class LifecycleToolProcessFactory(string mode) : IToolProcessFactory
    {
        public ProcessStartInfo? CapturedStartInfo { get; private set; }
        public bool ScratchExistedDuringRun { get; private set; }
        public Action? OnStarted { get; set; }

        public IToolProcess Create(ProcessStartInfo start)
        {
            CapturedStartInfo = start;
            var scratch = start.EnvironmentVariables["ETLSQL_SCRATCH_DIR"];
            ScratchExistedDuringRun = !string.IsNullOrEmpty(scratch) && Directory.Exists(scratch);
            return new LifecycleToolProcess(mode, OnStarted);
        }
    }

    private sealed class LifecycleToolProcess(string mode, Action? onStarted) : IToolProcess
    {
        private bool _killed;
        public int ExitCode => 0;
        public bool HasExited => mode == "success" || _killed;
        public StreamWriter StandardInput { get; } = new(new MemoryStream(), Encoding.UTF8);
        public StreamReader StandardOutput { get; } = new(new MemoryStream());
        public StreamReader StandardError { get; } = new(new MemoryStream());

        public void Start() => onStarted?.Invoke();
        public void Kill() => _killed = true;

        public Task WaitForExitAsync(CancellationToken token)
        {
            if (mode == "success" || _killed)
                return Task.CompletedTask;
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }

        public void Dispose()
        {
            StandardInput.Dispose();
            StandardOutput.Dispose();
            StandardError.Dispose();
        }
    }

    private sealed class RecordingProcessFactory : IToolProcessFactory
    {
        public List<ProcessStartInfo> StartedCommands { get; } = [];

        public IToolProcess Create(ProcessStartInfo start)
        {
            if (start.ArgumentList.Count == 0 || start.ArgumentList[0] == "run")
                StartedCommands.Add(start);
            return new StubToolProcess();
        }
    }

    private sealed class StubToolProcess : IToolProcess
    {
        public int ExitCode => 0;
        public bool HasExited => true;
        public StreamWriter StandardInput { get; } = new(new MemoryStream(), Encoding.UTF8);
        public StreamReader StandardOutput { get; } = new(new MemoryStream());
        public StreamReader StandardError { get; } = new(new MemoryStream());
        public void Start() { }
        public void Kill() { }
        public Task WaitForExitAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() { StandardInput.Dispose(); StandardOutput.Dispose(); StandardError.Dispose(); }
    }
}
