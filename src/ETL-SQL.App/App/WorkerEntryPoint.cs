using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.App;

/// <summary>
/// <c>ETL-SQL worker</c>: the cold protocol worker (this subsystem). <see cref="Program"/> selects it
/// before any other startup work, and it never returns to ordinary startup.
/// </summary>
/// <remarks>
/// Order:
/// <list type="number">
/// <item>Take the parent-created standard pipes as the private control channel (no inheritance).</item>
/// <item>Write <c>hello</c>.</item>
/// <item>Read exactly one bounded assignment frame, then require end of input.</item>
/// <item>Validate it, revalidating the configuration against this build's contract (version 4).</item>
/// <item>Read the script <b>once</b> from the run directory, compare length and SHA-256, keep those bytes.</item>
/// <item>Verify the identity envelope (read once from the run directory) against those bytes, the job and the tenant.</item>
/// <item>Admit the workspace policy from the run directory only (policy).</item>
/// <item>Install the frozen enterprise policy view, if any, and open the run's fresh audit spool (PA P6 c2).</item>
/// <item>Build the one contract configuration root and the services from it.</item>
/// <item>Write <c>accepted</c>. Only then: start file logging and execute the verified bytes.</item>
/// <item>Write one <c>result</c> frame and exit.</item>
/// </list>
/// Nothing before <c>accepted</c> runs script text, opens a connector or the network, or writes
/// outside the parent's run directory. A failure before <c>accepted</c> writes one fixed
/// <c>rejected</c> frame and no value. Enterprise policy is never read from the machine: an enrolled
/// assignment carries the parent's frozen view, which the worker checks against its binding and installs
/// once, before the services are built (PA P5 c3); a standalone assignment installs nothing. Security events
/// go only to the run's own audit spool, standalone or enrolled, and the <c>result</c> frame reports whether
/// any was lost (PA P6 c2).
/// </remarks>
internal static class WorkerEntryPoint
{
    internal const int ExitRejected = 2;
    internal const int ExitChannelUnavailable = 3;
    internal const int ExitAcceptanceUnreported = 4;

    internal static readonly TimeSpan AssignmentDeadline = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan EndOfInputDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ServiceConnectDeadline = TimeSpan.FromSeconds(30);

    /// <summary>Longer than the parent gives an operation, so the parent's own answer arrives first.</summary>
    private static readonly TimeSpan ServiceReplyTimeout = TimeSpan.FromMinutes(2);

    internal const string ResultUndeliveredMessage = "ETL-SQL worker result could not be delivered.";
    internal const string StateDeltaTooLargeMessage = "ETL-SQL worker job-state changes exceed a result's bounds; the run is reported as failed.";
    internal const string EnvelopeNotRemovedMessage = "ETL-SQL worker could not remove the consumed identity envelope.";

    /// <summary>The fixed stderr line for a worker that could not take its channel.</summary>
    internal const string ChannelUnavailableMessage = "ETL-SQL worker assignment rejected (W213).";

    internal static string Build =>
        typeof(WorkerEntryPoint).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    internal static async Task<int> RunAsync()
    {
        WorkerControlChannel channel;
        try
        {
            channel = WorkerControlChannel.TakeOwnership();
        }
        catch (WorkerProtocolException)
        {
            await Console.Error.WriteLineAsync(ChannelUnavailableMessage).ConfigureAwait(false);
            return ExitChannelUnavailable;
        }

        using (channel)
        {
            // No workspace policy lookup in this process reaches the file system: the run sees only
            // the policy admitted from its run directory (contract).
            WorkspacePolicyLoader.ConfineProcessToAdmission();
            // No orchestration store can be constructed in this process from here on.
            ETL_SQL.Core.Data.OrchestrationStoreGuard.DenyInThisProcess();
            // A sandbox worker's session state must stay removable by the orchestrator that mounted it.
            SandboxProcessUmask.ApplyToProcess();
            // The launch marker is the parent's, set at process creation: the only source of the claims minimum and
            // the launch expectations. It is checked with the assignment, before accepted.
            var marker = Environment.GetEnvironmentVariable(WorkerProtocolConstants.ProtocolMarkerEnvironmentName);
            // Removed at once, so no process the script starts is told where the channel is.
            var serviceAddress = Environment.GetEnvironmentVariable(WorkerServiceConstants.AddressEnvironmentName);
            Environment.SetEnvironmentVariable(WorkerServiceConstants.AddressEnvironmentName, null);
            return await RunOnChannelAsync(channel.Input, channel.Output, marker, CancellationToken.None, serviceAddress).ConfigureAwait(false);
        }
    }

    internal static async Task<int> RunOnChannelAsync(Stream input, Stream output, string? launchMarker, CancellationToken cancellationToken,
        string? serviceAddress = null)
    {
        await Send(output, new WorkerHelloFrame(WorkerProtocolConstants.ProtocolVersion, Build).Serialize(),
            WorkerProtocolConstants.HelloMaximumBytes, cancellationToken).ConfigureAwait(false);

        var read = await WorkerFrameCodec.ReadAsync(input, WorkerProtocolConstants.AssignmentMaximumBytes,
            AssignmentDeadline, cancellationToken).ConfigureAwait(false);
        if (read.Status != WorkerFrameReadStatus.Frame)
            return await RejectAsync(output, WorkerRejectionCode.Frame, null, cancellationToken).ConfigureAwait(false);

        var correlation = WorkerAssignmentReader.TryReadCorrelation(read.Body!);
        Admission admission;
        try
        {
            admission = await AdmitAsync(input, read.Body!, launchMarker, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkerProtocolException ex)
        {
            return await RejectAsync(output, ex.Code, correlation, cancellationToken).ConfigureAwait(false);
        }

        var assignment = admission.Assignment;
        try
        {
            WriteAcceptanceMarkerIfConfigured(assignment);
            await Send(output, WorkerReportFrame.Accepted(assignment.AttemptId, assignment.AssignmentId).Serialize(),
                WorkerProtocolConstants.AcceptedMaximumBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The parent cannot learn that execution began (or marker persistence failed): never start it.
            return ExitAcceptanceUnreported;
        }

        // ── Accepted: effects are permitted from here on. ──
        // Every workspace policy reader in this run sees the admitted policy only.
        using var workspacePolicy = WorkspacePolicyLoader.InstallAdmitted(admission.WorkspacePolicy);
        // The run includes the scripts its assignment carries, with those texts, and no others. An empty list allows none.
        using var includes = ETL_SQL.Core.Execution.Effects.ArtifactBinding.Attach(new(assignment.Includes));
        // The run is hosted: catalog entries without an access list follow the parent's decision,
        // and a run without an identity is unscoped, never local.
        using var legacyCatalogScope = LegacyCatalogAdmission.EnterRunScope(LegacyCatalogAdmission.Parse(
            WorkerContractConfiguration.Build(assignment.Configuration)[LegacyCatalogAdmission.ConfigurationPath]));
        DependencyInjectionSetup.InitializeWorkerAppLogger(admission.Services);
        string? envelope = null;
        var context = BuildRunContext(assignment, admission, observed => envelope = observed);
        int exitCode;
        Stream? service = null;
        try
        {
            // The launcher offers the service channel only when this run may need it.
            if (serviceAddress is not null)
            {
                service = await WorkerServicePipe.ConnectAsync(serviceAddress, ServiceConnectDeadline, cancellationToken).ConfigureAwait(false);
                admission.Services.GetRequiredService<WorkerParentChannel>().Client =
                    new WorkerServiceClient(service, service, assignment.AttemptId, assignment.AssignmentId, ServiceReplyTimeout);
            }
            if (assignment.JobKind == WorkerJobKind.Report && admission.ScriptBytes.Length == 0)
            {
                // Authorized zero-byte report job: full admission and acceptance already completed.
                exitCode = 0;
            }
            else
            {
                exitCode = await EngineRunner.Run(context).ConfigureAwait(false);
            }
        }
        catch (WorkerServiceChannelException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            exitCode = 1;
        }
        catch (Exception)
        {
            // The run's own diagnostics already went to standard error; the frame carries the outcome.
            exitCode = 1;
        }
        finally
        {
            // Before the result: the parent takes a result only once no operation can still arrive.
            if (service is not null) await service.DisposeAsync().ConfigureAwait(false);
        }

        // The run's job-state changes become the result's delta (durable dispatch C3). Changes beyond a result's bounds cannot be
        // reported whole, so the run reports failure and no delta: the parent never commits a partial state.
        WorkerJobStateDelta? delta = null;
        if (admission.Services.GetService(typeof(ETL_SQL.Core.Data.IAssignedJobState)) is ETL_SQL.Core.Data.IAssignedJobState assigned)
        {
            delta = WorkerJobStateDelta.TryCreate(assigned.BaseRevision, assigned.Changes);
            if (delta is null)
            {
                await Console.Error.WriteLineAsync(StateDeltaTooLargeMessage).ConfigureAwait(false);
                if (exitCode == 0) exitCode = 1;
            }
        }

        var body = SerializeResult(assignment, exitCode, envelope, delta);
        if (!await TrySendAsync(output, body, WorkerProtocolConstants.ResultMaximumBytes, cancellationToken).ConfigureAwait(false))
        {
            // The parent observes the missing result as an unknown outcome; say so where it captures.
            await Console.Error.WriteLineAsync(ResultUndeliveredMessage).ConfigureAwait(false);
        }
        return exitCode;
    }

    /// <summary>
    /// The result frame. An envelope that is not one JSON object, or that would take the frame over
    /// its limit, is dropped: the exit code still reaches the parent.
    /// </summary>
    /// <summary>
    /// Durably writes the acceptance marker when configured by the parent container runner, before
    /// the accepted frame is flushed or any script effect begins. Refuses links or reparse points.
    /// </summary>
    internal static void WriteAcceptanceMarkerIfConfigured(WorkerAssignment assignment)
    {
        var markerPath = Environment.GetEnvironmentVariable(WorkerProtocolConstants.AcceptanceMarkerPathEnvironmentName);
        if (string.IsNullOrWhiteSpace(markerPath))
            return;

        if (!Path.IsPathFullyQualified(markerPath))
            throw new InvalidOperationException("Acceptance marker path must be fully qualified.");

        if (File.Exists(markerPath) || Directory.Exists(markerPath))
        {
            if ((File.GetAttributes(markerPath) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Acceptance marker path must not be a link or reparse point.");
        }
        if (new FileInfo(markerPath).LinkTarget is not null)
            throw new IOException("Acceptance marker path must not be a symlink.");

        var parent = Path.GetDirectoryName(markerPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var content = System.Text.Encoding.UTF8.GetBytes(
            $"{assignment.AttemptId:D} {assignment.AssignmentId:D} {DateTimeOffset.UtcNow:O}\n");
        using var stream = new FileStream(
            markerPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128,
            FileOptions.WriteThrough);
        stream.Write(content);
        stream.Flush(flushToDisk: true);
    }

    internal static byte[] SerializeResult(WorkerAssignment assignment, int exitCode, string? envelope, WorkerJobStateDelta? state = null)
    {
        var withoutEnvelope = WorkerReportFrame.Result(assignment.AttemptId, assignment.AssignmentId, exitCode, null,
            SecurityEventRuntime.CurrentWorkerAuditReport(), state);
        try
        {
            var body = (withoutEnvelope with { EnvelopeJson = envelope }).Serialize();
            return body.Length <= WorkerProtocolConstants.ResultMaximumBytes ? body : withoutEnvelope.Serialize();
        }
        catch (System.Text.Json.JsonException)
        {
            return withoutEnvelope.Serialize();
        }
    }

    private sealed record Admission(
        WorkerAssignment Assignment, byte[] ScriptBytes, ExecutionIdentity? Identity,
        WorkspacePolicyAdmission WorkspacePolicy, IServiceProvider Services);

    private static async Task<Admission> AdmitAsync(Stream input, byte[] body, string? launchMarker, CancellationToken cancellationToken)
    {
        // Exactly one assignment: anything after it is refused, never read as configuration. Input
        // that neither ends nor continues in time, or whose end cannot be read, is a frame failure.
        switch (await WorkerFrameCodec.ExpectEndOfStreamAsync(input, EndOfInputDeadline, cancellationToken).ConfigureAwait(false))
        {
            case WorkerStreamEnd.EndOfStream:
                break;
            case WorkerStreamEnd.DataFollowed:
                throw new WorkerProtocolException(WorkerRejectionCode.ExtraInput);
            default:
                throw new WorkerProtocolException(WorkerRejectionCode.Frame);
        }

        var marker = WorkerLaunchMarker.Parse(launchMarker);
        var assignment = WorkerAssignmentReader.Read(body, DateTimeOffset.UtcNow);
        CheckBinding(marker, assignment);
        var scriptBytes = ReadScriptOnce(assignment);
        var identity = VerifyIdentity(assignment, scriptBytes);
        var workspacePolicy = WorkerRunDirectory.AdmitWorkspacePolicy(WorkerAssignmentReader.RunDirectoryOf(assignment.ScriptPath));
        CheckPolicyBinding(assignment.Binding, workspacePolicy);
        var enterprisePolicy = AdmitEnterprisePolicy(assignment);

        Microsoft.Extensions.Configuration.IConfigurationRoot configuration;
        try
        {
            configuration = WorkerContractConfiguration.Build(assignment.Configuration);
        }
        catch (WorkerContractValidationException)
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
        }

        // The frozen view is the runtime's policy before anything reads it: refresh and initialization then refuse.
        if (enterprisePolicy is not null)
        {
            try
            {
                EnterprisePolicyRuntime.InstallFrozenWorkerView(enterprisePolicy);
            }
            catch (InvalidOperationException)
            {
                throw new WorkerProtocolException(WorkerRejectionCode.Startup);
            }
        }

        // Every security event of this run goes to its own spool, and a lost one stops the run.
        try
        {
            OpenAuditSpool(assignment);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Startup);
        }

        IServiceProvider services;
        try
        {
            services = DependencyInjectionSetup.BuildWorkerServiceProvider(configuration, assignment.State);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Startup);
        }

        Program.ServiceProvider = services;
        return new Admission(assignment, scriptBytes, identity, workspacePolicy, services);
    }

    /// <summary>
    /// Opens the run's audit spool at the fixed <c>&lt;run dir&gt;/audit/spool.db</c> with the assignment's capacity and
    /// installs it as this process's only security-event sink (PA P6 c2, the design contract). The spool must be new: an
    /// existing <c>audit</c> entry was not written by this run, so it refuses rather than append to it.
    /// </summary>
    internal static void OpenAuditSpool(WorkerAssignment assignment)
    {
        var directory = WorkerAuditSpoolLayout.DirectoryOf(WorkerAssignmentReader.RunDirectoryOf(assignment.ScriptPath));
        if (Directory.Exists(directory) || File.Exists(directory) || new FileInfo(directory).LinkTarget is not null)
            throw new IOException("The run's audit spool already exists.");
        Directory.CreateDirectory(directory);
        var capacity = assignment.Audit;
        var spool = new SqliteSecurityEventOutboxFactory().Create(new SecurityEventOutboxOptions
        {
            DatabasePath = WorkerAuditSpoolLayout.PathOf(WorkerAssignmentReader.RunDirectoryOf(assignment.ScriptPath)),
            MaxBytes = capacity.MaxBytes,
            MaxPendingEvents = capacity.MaxEvents,
        });
        SecurityEventRuntime.EnterWorkerAuditMode(spool, capacity.MaxBytes, capacity.MaxEvents);
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The execution binding against the launch marker: the claims version is at least
    /// the marker's minimum (the minimum never comes from the assignment); the occurrence, attempt, assignment and job
    /// identity equal the marker's expectations; and the inputs digest equals the digest of the inputs this worker
    /// will consume. Any difference refuses before accepted.
    /// </summary>
    internal static void CheckBinding(WorkerLaunchMarker marker, WorkerAssignment assignment)
    {
        var binding = assignment.Binding;
        if (binding.ClaimsVersion < marker.ClaimsMin
            || !string.Equals(binding.OccurrenceId, marker.OccurrenceId, StringComparison.Ordinal)
            || assignment.AttemptId != marker.AttemptId
            || assignment.AssignmentId != marker.AssignmentId
            || !WorkerExecutionBindings.DigestEquals(
                WorkerExecutionInputs.JobIdentityDigest(assignment.JobName, assignment.JobRevision, assignment.AdHoc, assignment.JobKind), marker.JobSha256)
            || !WorkerExecutionBindings.DigestEquals(WorkerExecutionInputs.Digest(assignment), binding.InputsSha256))
            throw new WorkerProtocolException(WorkerRejectionCode.Binding);
    }

    /// <summary>
    /// The workspace policy the worker admitted, read once, against the binding: present with the same digest and
    /// length, or governed-absent with no policy at all. An unreadable or indeterminate policy already refused.
    /// </summary>
    internal static void CheckPolicyBinding(WorkerExecutionBinding binding, WorkspacePolicyAdmission admitted)
    {
        var matches = binding.PolicyGovernedAbsent
            ? admitted.Sha256 is null && admitted.Path is null
            : admitted.Length == binding.PolicyLength && WorkerExecutionBindings.DigestEquals(admitted.Sha256, binding.PolicySha256);
        if (!matches) throw new WorkerProtocolException(WorkerRejectionCode.Binding);
    }

    /// <summary>
    /// The frozen enterprise policy view of an enrolled assignment, or null for a standalone one (PA P5 c3, dispatch policy-15
    /// property 5). The view bytes are hashed against the binding first, and only those bytes are parsed: a view that
    /// differs from the bound one refuses W218 before it is read, and one that is not a valid worker view refuses W212.
    /// </summary>
    internal static EffectiveEnterprisePolicy? AdmitEnterprisePolicy(WorkerAssignment assignment)
    {
        var binding = assignment.Binding;
        if (assignment.PolicyView is not { } view)
            return binding.EnterprisePolicyStandalone
                ? null
                : throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        if (binding.EnterprisePolicyStandalone || view.LongLength != binding.EnterprisePolicyLength
            || !WorkerExecutionBindings.DigestEquals(WorkerExecutionBindings.Sha256(view), binding.EnterprisePolicySha256))
            throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        return WorkerPolicyView.Parse(view);
    }

    /// <summary>
    /// Reads the script exactly once from its run directory: one handle, a regular
    /// file that is not a link, exactly the declared length, and the declared SHA-256. The returned
    /// bytes are what runs.
    /// </summary>
    internal static byte[] ReadScriptOnce(WorkerAssignment assignment)
    {
        byte[] bytes;
        try
        {
            bytes = WorkerRunDirectory.ReadOnce(assignment.ScriptPath, WorkerAssignmentReader.MaximumScriptBytes,
                exactLength: assignment.ScriptLength);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Script);
        }
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(digest), System.Text.Encoding.ASCII.GetBytes(assignment.ScriptSha256)))
            throw new WorkerProtocolException(WorkerRejectionCode.Script);
        return bytes;
    }

    /// <summary>
    /// Verifies the per-run identity envelope against the verified bytes, the assignment's job and
    /// its tenant. The envelope is read once from the run directory and
    /// consumed whatever it holds. No envelope means no identity, which the reader permits only for
    /// an explicitly unscoped run. A run without a job accepts only an envelope without a job.
    /// </summary>
    private static ExecutionIdentity? VerifyIdentity(WorkerAssignment assignment, byte[] scriptBytes)
    {
        if (assignment.EnvelopePath is null) return null;
        string signed;
        byte[] envelopeBytes;
        try
        {
            // One read: the bytes hashed for the execution binding are the bytes validated.
            envelopeBytes = WorkerRunDirectory.ReadOnce(assignment.EnvelopePath, ProcessCallerIdentityEnvelope.MaximumBytes, consume: true);
            signed = StrictUtf8.GetString(envelopeBytes).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Text.DecoderFallbackException)
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Identity);
        }
        finally
        {
            TryDelete(assignment.EnvelopePath);
        }

        if (!WorkerExecutionBindings.DigestEquals(WorkerExecutionBindings.Sha256(envelopeBytes), assignment.Binding.EnvelopeSha256))
            throw new WorkerProtocolException(WorkerRejectionCode.Binding);

        ExecutionIdentity identity;
        try
        {
            identity = ProcessCallerIdentityEnvelope.ValidateAndConsume(
                signed, assignment.IdentityKey!, ProcessCallerIdentityEnvelope.ComputeScriptHash(scriptBytes), assignment.JobName,
                exactJobBinding: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException)
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Identity);
        }

        var envelopeTenant = string.IsNullOrWhiteSpace(identity.TenantId)
            ? null
            : ETL_SQL.Core.Multitenancy.TenantId.TryParse(identity.TenantId, out var parsed) ? parsed.Value : "\0invalid";
        if (!string.Equals(envelopeTenant, assignment.TenantId, StringComparison.Ordinal))
            throw new WorkerProtocolException(WorkerRejectionCode.Identity);
        return identity;
    }

    private static CliContext BuildRunContext(WorkerAssignment assignment, Admission admission, Action<string> observeEnvelope)
    {
        var context = new CliContext
        {
            Command = "run",
            ScriptFile = new FileInfo(assignment.ScriptPath),
            IsJsonMode = true,
            SessionId = assignment.SessionId,
            Resume = assignment.Resume,
            JobName = assignment.JobName,
            AssignedJobId = assignment.State is null ? null : assignment.JobId,
            IsStorelessWorker = true,
            IsOrchestratorWorker = true,
            VerifiedScriptBytes = admission.ScriptBytes,
            VerifiedExecutionIdentity = admission.Identity,
            DoneEnvelopeObserver = observeEnvelope,
        };
        foreach (var variable in assignment.Variables)
            context.Variables[variable.Name] = ETL_SQL.Core.Common.VariableOverrideValueParser.Parse(variable.Value);
        return context;
    }

    private static async Task<int> RejectAsync(
        Stream output, WorkerRejectionCode code, (Guid AttemptId, Guid AssignmentId)? correlation, CancellationToken cancellationToken)
    {
        // An undelivered rejection is observed by the parent as an uncertain outcome; the fixed line
        // below still reaches the stream it captures.
        await TrySendAsync(output, WorkerReportFrame.Rejected(code, correlation?.AttemptId, correlation?.AssignmentId).Serialize(),
            WorkerProtocolConstants.RejectedMaximumBytes, cancellationToken).ConfigureAwait(false);
        await Console.Error.WriteLineAsync($"ETL-SQL worker assignment rejected ({WorkerProtocolException.Format(code)}).").ConfigureAwait(false);
        return ExitRejected;
    }

    private static Task Send(Stream output, byte[] body, int maximum, CancellationToken cancellationToken) =>
        WorkerFrameCodec.WriteAsync(output, body, maximum, cancellationToken);

    /// <summary>Writes one frame; false when the parent's end of the channel is gone.</summary>
    private static async Task<bool> TrySendAsync(Stream output, byte[] body, int maximum, CancellationToken cancellationToken)
    {
        try
        {
            await Send(output, body, maximum, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes the consumed envelope. It was already validated and consumed in memory, so a failure
    /// is reported on standard error with no path and the parent removes its run directory.
    /// </summary>
    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(EnvelopeNotRemovedMessage);
        }
    }
}
