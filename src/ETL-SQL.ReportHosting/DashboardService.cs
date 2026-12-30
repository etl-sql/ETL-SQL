using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Security;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Reporting;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.ReportHosting
{
    /// <summary>
    /// Singleton service that owns the script path, parameter state, and
    /// the most-recently-built <see cref="ReportManifest"/>.
    ///
    /// On first access (or after <see cref="RebuildAsync"/>) the service:
    ///   1. Evaluates the .rptsql script in a fresh engine context
    ///   2. Calls <see cref="ManifestBuilder.BuildAsync"/> to snapshot all visual data
    ///   3. Caches the manifest so subsequent HTTP requests can return it cheaply
    ///
    /// Parameter changes from slicer interactions re-evaluate affected visuals
    /// and fall back to <see cref="RebuildAsync"/> when selective refresh cannot apply.
    /// </summary>
    public class DashboardService : IDisposable, IAsyncDisposable
    {
        private readonly string _scriptPath;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly TimeSpan _executionTimeout;
        private readonly string? _datasetCallerContext;
        private readonly int? _datasetOwningReportId;
        private readonly string? _datasetAtRestKey;
        private readonly string? _keyScope;
        private readonly string _storageRunId = $"report-{Guid.NewGuid():N}";
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly NativeChartLayoutProfile _layoutProfile;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<NativeChartLayoutCacheKey, NativeChartLayoutCacheEntry> _layoutCache = new();

        private bool _disposed;
        private readonly object _disposalSync = new();

        private IServiceScope? _currentScope;
        private ReportManifest? _manifest;
        private Evaluator? _evaluator;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _parameters = new(StringComparer.OrdinalIgnoreCase);
        // The report's own parameter values: what the script gives a parameter while no reader value replaces it.
        private readonly Dictionary<string, string> _defaultParameters = new(StringComparer.OrdinalIgnoreCase);
        // Parameter requests add pages outside _lock while a rebuild under it reads the set, so every
        // access takes this gate and the builder gets a copy.
        private readonly HashSet<string> _runPages = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Threading.Lock _runPagesGate = new();
        private readonly Dictionary<string, VisualDrillState> _drillStates = new(StringComparer.OrdinalIgnoreCase);

        public string ScriptDirectory => Path.GetDirectoryName(_scriptPath) ?? Directory.GetCurrentDirectory();

        public DashboardService(string scriptPath, IServiceScopeFactory scopeFactory, TimeSpan? executionTimeout = null, string? datasetCallerContext = null, int? datasetOwningReportId = null, string? datasetAtRestKey = null, ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity = null, string? keyScope = null, NativeChartLayoutProfile? layoutProfile = null)
        {
            _scriptPath = scriptPath ?? throw new ArgumentNullException(nameof(scriptPath));
            _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
            _executionTimeout = executionTimeout ?? TimeSpan.FromSeconds(30);
            _datasetCallerContext = datasetCallerContext;
            _datasetOwningReportId = datasetOwningReportId;
            _datasetAtRestKey = datasetAtRestKey;
            _executionIdentity = executionIdentity;
            _layoutProfile = layoutProfile ?? NativeChartLayoutProfile.Default;
            _keyScope = string.IsNullOrWhiteSpace(keyScope)
                ? null
                : ETL_SQL.Core.Multitenancy.TenantId.FromTrustedSource(keyScope).Value;
        }

        private readonly ETL_SQL.Core.Governance.ExecutionIdentity? _executionIdentity;

        public async ValueTask DisposeAsync()
        {
            lock (_disposalSync)
            {
                if (_disposed) return;
            }

            try
            {
                await _lock.WaitAsync();
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                lock (_disposalSync)
                {
                    if (_disposed) return;
                    _disposed = true;
                }

                if (_currentScope is IAsyncDisposable asyncScope)
                    await asyncScope.DisposeAsync();
                else
                    _currentScope?.Dispose();

                _currentScope = null;

                if (_evaluator != null)
                {
                    await _evaluator.DisposeAsync();
                    _evaluator = null;
                }
            }
            finally
            {
                try { _lock.Release(); } catch (ObjectDisposedException) { }
                _lock.Dispose();
            }
            GC.SuppressFinalize(this);
        }

        public void Dispose()
        {
            lock (_disposalSync)
            {
                if (_disposed) return;
            }

            try
            {
                _lock.Wait();
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                lock (_disposalSync)
                {
                    if (_disposed) return;
                    _disposed = true;
                }

                _currentScope?.Dispose();
                _currentScope = null;

                if (_evaluator != null)
                {
                    _evaluator.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    _evaluator = null;
                }
            }
            finally
            {
                try { _lock.Release(); } catch (ObjectDisposedException) { }
                _lock.Dispose();
            }
            GC.SuppressFinalize(this);
        }

        /// <summary>Returns the cached manifest, building it on first call.</summary>
        public Task<ReportManifest> GetManifestAsync() => GetManifestAsync(CancellationToken.None);

        /// <summary>Returns the cached manifest, building it on first call.</summary>
        public Task<ReportManifest> GetManifestAsync(CancellationToken ct) =>
            RebuildAsync(ct, onlyIfMissing: true);

        /// <summary>Compact single-visual layout patch returned by the responsive /layout endpoint.</summary>
        public sealed record VisualLayoutPatch(
            [property: System.Text.Json.Serialization.JsonPropertyName("visualName")] string VisualName,
            [property: System.Text.Json.Serialization.JsonPropertyName("nativeSvg")] string? NativeSvg,
            [property: System.Text.Json.Serialization.JsonPropertyName("layout")] NativeChartLayoutManifest Layout);

        /// <summary>
        /// Re-resolves one native visual for a bounded layout tier and returns only that visual's
        /// SVG and layout metadata, avoiding full-manifest cloning and serialization on resize.
        /// </summary>
        public async Task<VisualLayoutPatch?> ResolveVisualLayoutPatchAsync(string visualName, NativeChartLayoutTier tier)
        {
            if (string.IsNullOrWhiteSpace(visualName)) return null;
            if (_manifest == null) await GetManifestAsync();
            if (_manifest == null) return null;

            await _lock.WaitAsync();
            try
            {
                var source = _manifest.Visuals.FirstOrDefault(visual =>
                    visual.Name.Equals(visualName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (source == null || !NativeChartLayoutResolver.Supports(source)) return null;

                var entry = ResolveLayoutEntryLocked(source, tier);
                return new VisualLayoutPatch(source.Name, entry.NativeSvg, entry.Layout);
            }
            finally { _lock.Release(); }
        }

        /// <summary>
        /// Re-resolves one native visual for a bounded layout tier without querying its data source.
        /// The returned manifest is a delivery clone; the session's canonical manifest stays at its
        /// standard layout, and its parameter, selection, highlight, and drill state are preserved.
        /// </summary>
        public async Task<ReportManifest?> ResolveVisualLayoutAsync(string visualName, NativeChartLayoutTier tier)
        {
            if (string.IsNullOrWhiteSpace(visualName)) return null;
            if (_manifest == null) await GetManifestAsync();
            if (_manifest == null) return null;

            await _lock.WaitAsync();
            try
            {
                var source = _manifest.Visuals.FirstOrDefault(visual =>
                    visual.Name.Equals(visualName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (source == null || !NativeChartLayoutResolver.Supports(source)) return null;

                var entry = ResolveLayoutEntryLocked(source, tier);

                var result = CloneManifest(_manifest);
                var target = result.Visuals.First(item => item.Name.Equals(source.Name, StringComparison.OrdinalIgnoreCase));
                target.NativeSvg = entry.NativeSvg;
                target.PlotPlan = entry.PlotPlan;
                target.Interaction = entry.Interaction;
                target.Layout = entry.Layout;
                return result;
            }
            finally { _lock.Release(); }
        }

        private NativeChartLayoutCacheEntry ResolveLayoutEntryLocked(VisualManifest source, NativeChartLayoutTier tier)
        {
            var key = new NativeChartLayoutCacheKey(_scriptPath, source.Name, tier, _manifest!.BuiltAt.Ticks);
            if (_layoutCache.TryGetValue(key, out var entry))
                return entry;

            var working = source.ShallowCloneForLayout();
            NativeChartLayoutResolver.Resolve(working, tier, _layoutProfile);
            entry = new NativeChartLayoutCacheEntry(
                working.NativeSvg,
                working.PlotPlan,
                working.Interaction,
                working.Layout!);
            _layoutCache[key] = entry;
            TrimLayoutCache(_manifest.Visuals.Count);
            return entry;
        }

        /// <summary>Current parameter values (set by slicer interactions).</summary>
        public IReadOnlyDictionary<string, string> Parameters => _parameters;

        public ILineageTracker? CurrentLineageTracker => _evaluator?.LineageTracker;

        /// <summary>
        /// Governed <c>SHARED:</c> catalog aliases resolved during the most recent build,
        /// including parameterized targets and nested <c>RUN SCRIPT</c> calls.
        /// </summary>
        public IReadOnlyList<string> CurrentSharedConnectionDependencies =>
            _evaluator is null
                ? []
                : _evaluator.SharedConnectionDependencies
                    .OrderBy(alias => alias, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

        internal int NativeLayoutCacheEntryCount => _layoutCache.Count;

        private bool IsPaginatedPage(string pageName) =>
            _manifest?.Pages.Any(p =>
                p.Name.Equals(pageName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.Mode, "PAGINATED", StringComparison.OrdinalIgnoreCase)) == true;

        private bool HasPaginatedPages() =>
            _manifest?.Pages.Any(p => string.Equals(p.Mode, "PAGINATED", StringComparison.OrdinalIgnoreCase)) == true;

        private void MarkAllPaginatedPagesRun()
        {
            if (_manifest?.Pages == null) return;
            lock (_runPagesGate)
            {
                foreach (var page in _manifest.Pages.Where(p => string.Equals(p.Mode, "PAGINATED", StringComparison.OrdinalIgnoreCase)))
                    _runPages.Add(page.Name);
            }
        }

        /// <summary>
        /// Updates multiple parameters atomically and re-evaluates only the affected visuals.
        /// </summary>
        public async Task<ReportManifest> SetParametersAsync(IEnumerable<(string Name, string Value)> updates, bool isInteraction = false, string? pageName = null, string? sourceVisual = null, CancellationToken ct = default)
        {
            var updateList = updates.ToList();
            // Warm the session on first access so interaction calls have a live evaluator to work with.
            if (_manifest == null || _evaluator == null)
                await GetManifestAsync(ct);

            // Only update global context if NOT an interaction
            if (!isInteraction)
            {
                if (!string.IsNullOrWhiteSpace(pageName) && IsPaginatedPage(pageName))
                {
                    foreach (var (name, value) in updateList) _parameters[ParameterKey(name)] = value;
                    lock (_runPagesGate) _runPages.Add(pageName);
                    return await RebuildAsync(ct);
                }

                if (string.IsNullOrWhiteSpace(pageName) && HasPaginatedPages())
                {
                    foreach (var (name, value) in updateList) _parameters[ParameterKey(name)] = value;
                    MarkAllPaginatedPagesRun();
                    return await RebuildAsync(ct);
                }
            }

            await _lock.WaitAsync(ct);
            try
            {
                // Checked under the lock: a rebuild in flight holds it with no evaluator, and a
                // parameter change must wait for that rebuild instead of rebuilding without its value.
                if (_evaluator != null && _manifest != null)
                {
                    if (!isInteraction && updateList.Count == 0 && _manifest.IsInteraction)
                    {
                        var resetBuilder = new ManifestBuilder(_evaluator);
                        foreach (var visualDef in _evaluator.ReportContext.VisualDefinitions.Values)
                        {
                            var visual = _manifest.Visuals.FirstOrDefault(item =>
                                item.Name.Equals(visualDef.Name, StringComparison.OrdinalIgnoreCase));
                            if (visual == null) continue;
                            _drillStates.TryGetValue(visual.Name, out var drillState);
                            await resetBuilder.RefreshVisualAsync(visualDef, visual, drillState: drillState);
                        }
                        _manifest.BuiltAt = DateTime.UtcNow;
                        _manifest.IsInteraction = false;
                        return _manifest;
                    }

                    var refreshManifest = isInteraction ? _manifest : CloneManifest(_manifest);
                    int refreshCount = await ReportInteractionRefresher.RefreshAffectedVisualsAsync(_evaluator, refreshManifest, updateList, isInteraction, sourceVisual);
                    if (!isInteraction)
                    {
                        // One reference swap publishes the complete parameter/visual state.
                        _manifest = refreshManifest;
                        var committedNames = _manifest.CascadeTransaction?.ChangedParameters
                            ?? updateList.Select(update => update.Name).ToList();
                        foreach (var (name, _) in updateList)
                        {
                            var normalized = name.StartsWith('@') ? name : '@' + name;
                            if (_manifest.Parameters.TryGetValue(normalized, out var committedValue))
                                _parameters[ParameterKey(name)] = committedValue;
                        }
                        foreach (var name in committedNames.Where(committed =>
                                     !updateList.Any(update => string.Equals(
                                         update.Name.TrimStart('@'), committed.TrimStart('@'),
                                         StringComparison.OrdinalIgnoreCase))))
                        {
                            var normalized = name.StartsWith('@') ? name : '@' + name;
                            if (_manifest.Parameters.TryGetValue(normalized, out var committedValue))
                                _parameters[ParameterKey(name)] = committedValue;
                        }
                        foreach (var name in committedNames)
                        {
                            var varName = name.StartsWith('@') ? name : '@' + name;
                            if (_manifest.Parameters.TryGetValue(varName, out var value))
                                _evaluator.ReportContext.BaselineParameters[varName] = value;
                        }
                        _manifest.BuiltAt = DateTime.UtcNow;
                        _manifest.IsInteraction = false;
                        return _manifest;
                    }
                    if (refreshCount > 0)
                    {
                        _manifest.BuiltAt = DateTime.UtcNow;
                        _manifest.IsInteraction = true;
                        return _manifest;
                    }
                }
            }
            finally { _lock.Release(); }

            // No live evaluator (its last rebuild failed): the rebuild is the only way the value
            // takes effect, so it must carry it.
            if (!isInteraction)
                foreach (var (name, value) in updateList) _parameters[ParameterKey(name)] = value;
            var result = await RebuildAsync(ct);
            result.IsInteraction = isInteraction;
            return result;
        }

        /// <summary>
        /// Updates one parameter and re-evaluates only the affected visuals.
        /// </summary>
        public async Task<ReportManifest> SetParameterAsync(string name, string value, bool isInteraction = false, string? pageName = null, CancellationToken ct = default)
            => await SetParametersAsync(new[] { (name, value) }, isInteraction, pageName, ct: ct);

        /// <summary>
        /// Applies an author bookmark by name as one server-side transaction: resolve the envelope,
        /// validate/reconcile every reference and typed value against the current manifest, stage the
        /// parameter reconciliation and affected visual refreshes through the cascading-parameter engine,
        /// then publish one manifest carrying the resolved <see cref="ReportManifest.AppliedState"/>. On any
        /// failure nothing is applied (the live manifest is untouched) and the returned manifest reports
        /// the error. The active page and presentation state are carried on the published manifest for the
        /// client to apply as one deterministic swap — never as a second request.
        /// </summary>
        public Task<ReportManifest> ApplyBookmarkAsync(string bookmarkName)
            => ApplyResolvedStateAsync(bookmarkName, null, null);

        /// <summary>
        /// Applies a resolved-state envelope (a Portal saved view) as one server-side transaction, with the
        /// same atomic contract as <see cref="ApplyBookmarkAsync"/>. <paramref name="currentScriptHash"/>
        /// enables report-revision drift warnings.
        /// </summary>
        public Task<ReportManifest> ApplySavedViewAsync(ETL_SQL.Core.Reporting.ResolvedReportState state, string? currentScriptHash = null)
            => ApplyResolvedStateAsync(null, state, currentScriptHash);

        private async Task<ReportManifest> ApplyResolvedStateAsync(
            string? bookmarkName,
            ETL_SQL.Core.Reporting.ResolvedReportState? providedState,
            string? currentScriptHash)
        {
            if (_manifest == null || _evaluator == null)
                await GetManifestAsync();
            if (_manifest == null || _evaluator == null)
                throw new InvalidOperationException("Report manifest is not available.");

            await _lock.WaitAsync();
            try
            {
                // Resolve the requested envelope.
                ETL_SQL.Core.Reporting.ResolvedReportState? requested = providedState;
                if (requested == null && bookmarkName != null)
                {
                    requested = BookmarkApplicationService.ResolveAuthorBookmark(_manifest, bookmarkName);
                    if (requested == null)
                    {
                        var notFound = CloneManifest(_manifest);
                        notFound.AppliedState = null;
                        notFound.StateWarnings = new List<string> { $"Bookmark '{bookmarkName}' was not found." };
                        notFound.Error = $"Bookmark '{bookmarkName}' was not found.";
                        return notFound;
                    }
                }
                requested ??= new ETL_SQL.Core.Reporting.ResolvedReportState();

                // Validate/reconcile against the current manifest (unknown refs dropped with warnings).
                var reconciliation = BookmarkApplicationService.Reconcile(_manifest, requested, currentScriptHash);
                // Author bookmarks are source-controlled declarations and must be wholly valid. Saved
                // views are reader-owned persisted state and deliberately tolerate revision drift.
                if (providedState == null && reconciliation.HasWarnings)
                {
                    var invalid = CloneManifest(_manifest);
                    invalid.AppliedState = null;
                    invalid.StateWarnings = reconciliation.Warnings;
                    invalid.Error = $"Bookmark '{bookmarkName}' is invalid and was not applied.";
                    return invalid;
                }
                var resolved = reconciliation.State;

                // Stage on a clone so a failure leaves the live manifest untouched (no partial apply).
                var staged = CloneManifest(_manifest);
                var updates = resolved.Parameters
                    .Select(p => (p.Key, p.Value.ToCanonicalString()))
                    .ToList();

                try
                {
                    if (updates.Count > 0)
                        await ReportInteractionRefresher.RefreshAffectedVisualsAsync(_evaluator, staged, updates, isInteraction: false);
                }
                catch (Exception ex)
                {
                    // The cascade refresh threw — roll back (variables restored by the refresher) and
                    // apply nothing. Report the failure on an unpublished copy of the live manifest.
                    _evaluator.Logger.Warning($"[Bookmark] Application failed and was rolled back: {ex.Message}");
                    var failed = CloneManifest(_manifest);
                    failed.AppliedState = null;
                    failed.StateWarnings = new List<string> { "The bookmark could not be applied and no changes were made." };
                    failed.Error = ex.Message;
                    return failed;
                }

                // Success: attach the resolved presentation state and publish with one reference swap.
                staged.AppliedState = resolved;
                staged.StateWarnings = reconciliation.Warnings.Count > 0 ? reconciliation.Warnings : null;
                staged.BuiltAt = DateTime.UtcNow;
                staged.IsInteraction = false;
                _manifest = staged;

                // Mirror committed parameter values into the host's parameter cache and baseline.
                foreach (var (name, _) in updates)
                {
                    var normalized = name.StartsWith('@') ? name : '@' + name;
                    if (_manifest.Parameters.TryGetValue(normalized, out var committed))
                    {
                        _parameters[ParameterKey(name)] = committed;
                        _evaluator.ReportContext.BaselineParameters[normalized] = committed;
                    }
                }

                return _manifest;
            }
            finally { _lock.Release(); }
        }

        // One cache key per parameter: "@Region" and "Region" name the same variable.
        private static string ParameterKey(string name) => name.TrimStart('@');

        /// <summary>
        /// Puts the report's own parameter values beside the current ones, so a page that is reloaded
        /// after a reader's choice still knows what to reset to. Call it after a run of the script,
        /// under the lock. Only parameters the manifest already carries are named.
        /// </summary>
        private void StampDefaultParameters(ReportManifest manifest)
        {
            manifest.DefaultParameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in manifest.Parameters)
            {
                if (!_parameters.ContainsKey(ParameterKey(name))) _defaultParameters[name] = value;
                if (_defaultParameters.TryGetValue(name, out var own)) manifest.DefaultParameters[name] = own;
            }
        }

        private static ReportManifest CloneManifest(ReportManifest manifest)
        {
            var cloned = JsonSerializer.Deserialize<ReportManifest>(JsonSerializer.Serialize(manifest))
                ?? throw new InvalidOperationException("Unable to stage the report manifest.");
            for (var i = 0; i < manifest.Visuals.Count && i < cloned.Visuals.Count; i++)
            {
                var source = manifest.Visuals[i];
                var target = cloned.Visuals[i];
                target.Options = new Dictionary<string, string>(source.Options, StringComparer.OrdinalIgnoreCase);
                target.ResolvedMapFile = source.ResolvedMapFile;
                target.GeographicGeometry = source.GeographicGeometry;
                if (source.RowDetailKeys is not null)
                {
                    target.RowDetailKeys = source.RowDetailKeys
                        .Select(row => new Dictionary<string, object?>(row, row.Comparer))
                        .ToList();
                }
                if (source.MicroCharts is not null && target.MicroCharts is not null)
                {
                    for (var j = 0; j < source.MicroCharts.Count && j < target.MicroCharts.Count; j++)
                        target.MicroCharts[j].PlotPlan = source.MicroCharts[j].PlotPlan;
                }
            }
            return cloned;
        }

        public async Task<(string Message, bool Refresh)> RunScriptAsync(string scriptPath, Dictionary<string, string> parameters)
        {
            // Action scripts run in the report's session: warm it first so they get the configured
            // evaluator (tenant storage, path policy, datasets, temp tables), never a bare one.
            if (_evaluator == null)
                await GetManifestAsync();

            await _lock.WaitAsync();
            try
            {
                if (!SafePath.TryResolveWithinRoot(ScriptDirectory, scriptPath, out var fullPath))
                    return ($"Script path is outside the report directory: {scriptPath}", false);

                if (!File.Exists(fullPath))
                    return ($"Script file not found: {scriptPath}", false);

                var source = await File.ReadAllTextAsync(fullPath);

                var evaluator = _evaluator;
                if (evaluator == null)
                    return ("The report session is not available.", false);

                // Relative paths inside the action script resolve from the action script's folder.
                var previousScriptPath = evaluator.CurrentScriptPath;
                evaluator.CurrentScriptPath = fullPath;
                evaluator.AllowInteractivePasswordPrompt = false;
                try
                {
                    // Set action-specific parameters
                    foreach (var (pName, pValue) in parameters)
                    {
                        var varName = pName.StartsWith('@') ? pName : '@' + pName;
                        if (!evaluator.ContainsVariable(varName))
                            evaluator.DeclareVariable(varName, pValue, new VariableMetadata { IsInput = true });
                        else
                            evaluator.SetVariable(varName, pValue);
                    }

                    var lexer = new Lexer(source);
                    var tokens = lexer.Tokenize();
                    var parser = new Parser(tokens, source);
                    var script = parser.Parse();

                    using var timeoutCts = new CancellationTokenSource(_executionTimeout);
                    await evaluator.Evaluate(script, timeoutCts.Token);

                    // Heuristic: refresh if script looks like it modified data
                    bool needsRefresh = source.Contains("INSERT", StringComparison.OrdinalIgnoreCase) ||
                                       source.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                                       source.Contains("DELETE", StringComparison.OrdinalIgnoreCase) ||
                                       source.Contains("MERGE", StringComparison.OrdinalIgnoreCase);

                    return ("Script executed successfully.", needsRefresh);
                }
                catch (Exception ex)
                {
                    return ($"Script execution failed: {ex.Message}", false);
                }
                finally
                {
                    evaluator.CurrentScriptPath = previousScriptPath;
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<ReportManifest?> RefreshVisualsAsync(IEnumerable<string> visualNames)
        {
            if (_manifest == null || _evaluator == null)
                await GetManifestAsync();
            if (_manifest == null || _evaluator == null) return null;

            var targets = visualNames
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (targets.Count == 0) return null;

            await _lock.WaitAsync();
            try
            {
                var builder = new ManifestBuilder(_evaluator);
                foreach (var target in targets)
                {
                    var vm = _manifest.Visuals.FirstOrDefault(v => v.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
                    if (vm == null) return null;
                    if (!_evaluator.ReportContext.VisualDefinitions.TryGetValue(vm.Name, out var vStmt))
                        return null;

                    _drillStates.TryGetValue(vm.Name, out var drillState);
                    await builder.RefreshVisualAsync(vStmt, vm, null, drillState);
                }

                _manifest.BuiltAt = DateTime.UtcNow;
                _manifest.IsInteraction = true;
                return _manifest;
            }
            finally { _lock.Release(); }
        }

        /// <summary>Full rebuild: re-evaluate the script and re-snapshot all visuals.</summary>
        public Task<ReportManifest> RebuildAsync() => RebuildAsync(CancellationToken.None);

        /// <summary>Full rebuild: re-evaluate the script and re-snapshot all visuals.</summary>
        public Task<ReportManifest> RebuildAsync(CancellationToken ct) =>
            RebuildAsync(ct, onlyIfMissing: false);

        private async Task<ReportManifest> RebuildAsync(CancellationToken ct, bool onlyIfMissing)
        {
            await _lock.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (onlyIfMissing && _manifest != null)
                {
                    StampDefaultLayouts(_manifest);
                    // HTTP callers serialize after this lock is released, when interactions can mutate the live manifest.
                    return CloneManifest(_manifest);
                }
                _drillStates.Clear();
                var source = await File.ReadAllTextAsync(_scriptPath, ct);

                var lexer = new Lexer(source);
                var tokens = lexer.Tokenize();
                var parser = new Parser(tokens, source);
                var script = parser.Parse();

                if (_currentScope != null)
                {
                    if (_currentScope is IAsyncDisposable ad)
                        await ad.DisposeAsync();
                    else
                        _currentScope.Dispose();

                    _currentScope = null;
                }

                if (_evaluator != null)
                {
                    await _evaluator.DisposeAsync();
                    _evaluator = null;
                }

                _currentScope = _scopeFactory.CreateScope();
                var evaluator = _currentScope.ServiceProvider.GetRequiredService<Evaluator>();
                _evaluator = evaluator;
                evaluator.CurrentScriptPath = _scriptPath;
                evaluator.AllowInteractivePasswordPrompt = false;
                evaluator.ExecutionIdentity = _executionIdentity;
                var portalConfig = _currentScope.ServiceProvider.GetService<ETL_SQL.Portal.PortalConfig>();
                var persistedTenant = portalConfig?.SharedTenancy.Enabled == true
                    && !string.IsNullOrWhiteSpace(_keyScope)
                        ? ETL_SQL.Core.Multitenancy.TenantContext.FromVerifiedCredential(_keyScope)
                        : null;
                var storageAuthority = _currentScope.ServiceProvider
                    .GetService<ETL_SQL.Core.Multitenancy.ITenantStorageHostAuthorityProvider>()
                    ?.GetAuthority(persistedTenant);
                if (storageAuthority is not null)
                {
                    evaluator.StorageCapability = storageAuthority.CreateRunCapability(_storageRunId);
                    evaluator.SessionRoot = storageAuthority.CheckpointRoot;
                }
                else if (portalConfig?.SharedTenancy.Enabled == true && !string.IsNullOrWhiteSpace(_keyScope))
                {
                    evaluator.SecurityService.ProtectionMode = ETL_SQL.Services.PathProtectionMode.Defined;
                }
                var registry = _currentScope.ServiceProvider.GetService<IDatasetRegistry>();
                if (registry != null)
                {
                    evaluator.DatasetRegistry = registry;
                    evaluator.DatasetCallerContext = _datasetCallerContext;
                    evaluator.DatasetOwningReportId = _datasetOwningReportId;
                    evaluator.DatasetAtRestKey = _datasetAtRestKey;
                    evaluator.DatasetKeyMaterialProvider =
                        _currentScope.ServiceProvider.GetService<IKeyMaterialProvider>();
                    evaluator.DatasetKeyScope = _keyScope
                        ?? (string.IsNullOrWhiteSpace(portalConfig?.TenantId)
                            ? "portal-host"
                            : portalConfig.TenantId);
                }

                evaluator.CheckpointKeyScope = _keyScope;

                evaluator.RedirectOutput = true;

                // Security Hardening (CR-S1): Inject current parameter values directly into the scope
                // instead of concatenating source text. This prevents script injection.
                foreach (var (name, value) in _parameters)
                {
                    var varName = name.StartsWith('@') ? name : '@' + name;
                    evaluator.DeclareVariable(varName, value, new VariableMetadata { IsInput = true });
                    evaluator.ReportContext.BaselineParameters[varName] = value;
                }

                using var timeoutCts = new CancellationTokenSource(_executionTimeout);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);

                try
                {
                    await evaluator.Evaluate(script, linkedCts.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Build a "failure" manifest that still contains the logs and execution tree
                    var failBuilder = new ManifestBuilder(evaluator);
                    _manifest = await failBuilder.BuildAsync(_scriptPath);
                    _manifest.Error = ex.Message;
                    StampDefaultParameters(_manifest);
                    StampDefaultLayouts(_manifest);
                    return onlyIfMissing ? CloneManifest(_manifest) : _manifest;
                }

                ct.ThrowIfCancellationRequested();
                var builder = new ManifestBuilder(evaluator);
                HashSet<string> runPages;
                lock (_runPagesGate) runPages = new HashSet<string>(_runPages, StringComparer.OrdinalIgnoreCase);
                _manifest = await builder.BuildAsync(_scriptPath, runPages: runPages);
                StampDefaultParameters(_manifest);
                StampDefaultLayouts(_manifest);

                return onlyIfMissing ? CloneManifest(_manifest) : _manifest;
            }
            finally
            {
                _lock.Release();
            }
        }

        /// <summary>
        /// Drills into the next hierarchy level for a DRILL_IN visual.
        /// Filters rows to those matching <paramref name="clickedValue"/> at the current level,
        /// then re-renders the visual grouped by the next level column.
        /// </summary>
        public async Task<ReportManifest?> DrillInAsync(string visualName, string clickedValue)
        {
            if (_manifest == null || _evaluator == null)
                await GetManifestAsync();
            if (_manifest == null || _evaluator == null) return null;

            // Drill state and the manifest are read and written only under the lock: concurrent
            // requests on one session must not race on the drill-state dictionary.
            await _lock.WaitAsync();
            try
            {
                if (_manifest == null || _evaluator == null) return null;
                var vm = _manifest.Visuals.FirstOrDefault(v => v.Name.Equals(visualName, StringComparison.OrdinalIgnoreCase));
                var action = vm?.Actions?.FirstOrDefault(a => a.Type == "DRILL_IN");
                if (vm == null || action?.Hierarchy == null) return null;

                var hierarchy = action.Hierarchy;
                _drillStates.TryGetValue(visualName, out var existing);
                var path = existing?.Path.ToList() ?? new List<(string, string)>();
                if (path.Count + 1 >= hierarchy.Length) return _manifest; // already at leaf

                path.Add((hierarchy[path.Count], clickedValue));
                _drillStates[visualName] = new VisualDrillState(hierarchy, path);

                if (!_evaluator.ReportContext.VisualDefinitions.TryGetValue(visualName, out var vStmt))
                    return _manifest;
                var builder = new ManifestBuilder(_evaluator);
                await builder.RefreshVisualAsync(vStmt, vm, null, _drillStates[visualName]);
                _manifest.BuiltAt = DateTime.UtcNow;
            }
            finally { _lock.Release(); }

            return _manifest;
        }

        /// <summary>
        /// Drills up to <paramref name="targetDepth"/> (0 = root) for a DRILL_IN visual.
        /// </summary>
        public async Task<ReportManifest?> DrillUpAsync(string visualName, int targetDepth)
        {
            if (_manifest == null || _evaluator == null)
                await GetManifestAsync();
            if (_manifest == null || _evaluator == null) return null;

            await _lock.WaitAsync();
            try
            {
                if (_manifest == null || _evaluator == null) return null;
                var vm = _manifest.Visuals.FirstOrDefault(v => v.Name.Equals(visualName, StringComparison.OrdinalIgnoreCase));
                if (vm == null) return null;

                if (targetDepth <= 0)
                    _drillStates.Remove(visualName);
                else if (_drillStates.TryGetValue(visualName, out var existing))
                    _drillStates[visualName] = existing with { Path = existing.Path.Take(targetDepth).ToList() };

                if (!_evaluator.ReportContext.VisualDefinitions.TryGetValue(visualName, out var vStmt))
                    return _manifest;
                _drillStates.TryGetValue(visualName, out var newState);
                var builder = new ManifestBuilder(_evaluator);
                await builder.RefreshVisualAsync(vStmt, vm, null, newState);
                _manifest.BuiltAt = DateTime.UtcNow;
            }
            finally { _lock.Release(); }

            return _manifest;
        }

        /// <summary>
        /// Checks whether the cached manifest is stale (script file has changed or TTL expired).
        /// </summary>
        public bool IsStale(TimeSpan? ttl = null)
        {
            if (_manifest == null) return true;
            return new SnapshotStore().IsStale(_manifest, _scriptPath, ttl);
        }

        private void StampDefaultLayouts(ReportManifest manifest)
        {
            foreach (var visual in manifest.Visuals.Where(item => item.Layout is null))
                NativeChartLayoutResolver.StampDefault(visual, _layoutProfile);
        }

        private void TrimLayoutCache(int visualCount)
        {
            var limit = Math.Max(7, visualCount * 10);
            if (_layoutCache.Count <= limit) return;
            var currentTicks = _manifest?.BuiltAt.Ticks;
            foreach (var key in _layoutCache.Keys.Where(item => item.ManifestTicks != currentTicks))
                _layoutCache.TryRemove(key, out _);
        }

        private readonly record struct NativeChartLayoutCacheKey(
            string Report,
            string Visual,
            NativeChartLayoutTier Tier,
            long ManifestTicks);

        private sealed record NativeChartLayoutCacheEntry(
            string? NativeSvg,
            ETL_SQL.Reporting.Semantics.PlotPlan? PlotPlan,
            InteractionManifest? Interaction,
            NativeChartLayoutManifest Layout);

    }
}
