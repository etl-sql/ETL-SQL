using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Reporting;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Portal
{
    /// <summary>
    /// Live HTTP connection to a remote ETL-SQL Portal.
    /// Acquires a JWT on first use and dispatches portal admin statements to the portal REST API.
    /// </summary>
    public sealed class PortalDataSource : IPortalAdminConnection, ICatalogFunctionSource
    {
        private readonly string _baseUrl;
        private readonly string _username;
        private readonly string _password;
        private readonly ILogger _logger;
        private readonly HttpClient _http;
        // A WithTable view borrows its parent's client; only the connection that created it disposes it.
        private readonly bool _ownsHttp = true;
        private readonly string? _tableName;
        private readonly string[]? _catalogArguments;
        private string? _token;
        private DateTime _tokenExpiry = DateTime.MinValue;
        // Set only by WithAccessToken: a caller-supplied bearer token used as is, never a password login.
        private string? _accessToken;

        // What earlier statements of the plan being built on this connection would create. A read-only
        // plan cannot see them in the Portal, so without this every reference a script makes to its own
        // new group, user, folder, report or alert fails planning against an empty target.
        private readonly HashSet<string> _plannedGroups = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _plannedUsers = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _plannedFolders = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _plannedReports = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _plannedAlerts = new(StringComparer.OrdinalIgnoreCase);

        private static readonly JsonSerializerOptions _json = new()
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public string Path => _baseUrl;
        public string ConnectorType => "PORTAL";
        public WriteContract Writes => WriteContract.ReadOnly;
        public Dictionary<string, string>? Options { get; }

        public PortalDataSource(string baseUrl, string username, string password, ILogger logger)
        {
            _baseUrl = baseUrl.TrimEnd('/');
            _username = username;
            _password = password;
            _logger = logger;
            _http = PolicyBoundHttp.CreateClient(baseAddress: new Uri(_baseUrl + "/"));
            _tableName = null;
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["HOST"] = baseUrl,
                ["USER"] = username,
                ["PASSWORD"] = "********"
            };
        }

        private PortalDataSource(PortalDataSource other, string tableName, string[]? arguments = null)
        {
            _baseUrl = other._baseUrl;
            _username = other._username;
            _password = other._password;
            _logger = other._logger;
            _http = other._http;
            _ownsHttp = false;
            _token = other._token;
            _tokenExpiry = other._tokenExpiry;
            _accessToken = other._accessToken;
            _tableName = tableName;
            _catalogArguments = arguments;
            Options = other.Options;
        }

        /// <summary>
        /// Test/DI constructor: drives the connector over a caller-supplied <see cref="HttpClient"/>
        /// (for example one built over an in-memory test-server handler). The client's
        /// <see cref="HttpClient.BaseAddress"/> must point at the portal root.
        /// </summary>
        public PortalDataSource(HttpClient http, string username, string password, ILogger logger)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _baseUrl = http.BaseAddress?.ToString().TrimEnd('/') ?? "";
            _username = username;
            _password = password;
            _logger = logger;
            _tableName = null;
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["HOST"] = _baseUrl,
                ["USER"] = username,
                ["PASSWORD"] = "********"
            };
        }

        /// <summary>
        /// Connects with a bearer token the caller already holds, for example one a tenant
        /// administrator obtained through single sign-on. A Shared Portal refuses password sign-in
        /// because a password cannot name a tenant; the token carries the tenant it was issued for, and
        /// the Portal enforces that tenant and the token's roles. The token is never refreshed: when it
        /// expires the Portal answers 401 and the caller signs in again.
        /// </summary>
        public static PortalDataSource WithAccessToken(string baseUrl, string accessToken, ILogger logger) =>
            WithAccessToken(new PortalDataSource(baseUrl, string.Empty, string.Empty, logger), accessToken);

        /// <inheritdoc cref="WithAccessToken(string, string, ILogger)"/>
        public static PortalDataSource WithAccessToken(HttpClient http, string accessToken, ILogger logger) =>
            WithAccessToken(new PortalDataSource(http, string.Empty, string.Empty, logger), accessToken);

        private static PortalDataSource WithAccessToken(PortalDataSource source, string accessToken)
        {
            if (string.IsNullOrWhiteSpace(accessToken))
                throw new ArgumentException("An access token is required.", nameof(accessToken));
            source._accessToken = accessToken.Trim();
            source.Options!["USER"] = "(access token)";
            source.Options.Remove("PASSWORD");
            return source;
        }

        // ── IDataSource (stub — portal connections don't support read/write) ───────
        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(_tableName))
                throw new NotSupportedException("PORTAL connections do not support SELECT without a target eng.* table.");

            await EnsureAuthenticatedAsync();

            string cleanName = _tableName.Trim();
            string? functionArg = null;

            int lp = cleanName.IndexOf('(');
            if (lp >= 0 && cleanName.EndsWith(")"))
            {
                var argStr = cleanName.Substring(lp + 1, cleanName.Length - lp - 2).Trim();
                if ((argStr.StartsWith('\'') && argStr.EndsWith('\'')) || (argStr.StartsWith('"') && argStr.EndsWith('"')))
                {
                    argStr = argStr.Substring(1, argStr.Length - 2);
                }
                functionArg = argStr;
                cleanName = cleanName.Substring(0, lp).Trim();
            }

            if (cleanName.StartsWith("eng.", StringComparison.OrdinalIgnoreCase))
            {
                cleanName = cleanName.Substring(4);
            }

            string[] funcArgs = _catalogArguments ?? (functionArg != null
                ? functionArg.Split(',').Select(s => s.Trim().Trim('\'', '"')).ToArray()
                : Array.Empty<string>());

            string url;

            if (cleanName.Equals("users", StringComparison.OrdinalIgnoreCase))
            {
                url = "api/admin/users";
            }
            else if (cleanName.Equals("connections", StringComparison.OrdinalIgnoreCase) || cleanName.Equals("connection_config", StringComparison.OrdinalIgnoreCase))
            {
                url = "api/admin/connections";
            }
            else if (cleanName.Equals("sessions", StringComparison.OrdinalIgnoreCase) || cleanName.Equals("active_sessions", StringComparison.OrdinalIgnoreCase))
            {
                url = "api/admin/sessions";
            }
            else if (cleanName.Equals("reports", StringComparison.OrdinalIgnoreCase))
            {
                url = "api/admin/reports";
            }
            else if (cleanName.Equals("subscriptions", StringComparison.OrdinalIgnoreCase))
            {
                url = "api/subscriptions";
            }
            else if (cleanName.Equals("recent_reports", StringComparison.OrdinalIgnoreCase))
            {
                var limit = funcArgs.Length > 0 && int.TryParse(funcArgs[0], out var l) ? l : 20;
                url = $"api/catalog/recent?limit={limit}";
            }
            else if (cleanName.Equals("favorites", StringComparison.OrdinalIgnoreCase))
            {
                var limit = 50;
                if (funcArgs.Length > 0)
                {
                    var userVal = funcArgs[0];
                    if (int.TryParse(userVal, out var l))
                    {
                        limit = l;
                        url = $"api/catalog/favorites?limit={limit}";
                    }
                    else
                    {
                        var userId = await LookupUserIdAsync(userVal);
                        url = $"api/admin/users/{userId}/favorites?limit={limit}";
                    }
                }
                else
                {
                    url = $"api/catalog/favorites?limit={limit}";
                }
            }
            else if (cleanName.Equals("usage_metrics", StringComparison.OrdinalIgnoreCase))
            {
                var days = funcArgs.Length > 0 && int.TryParse(funcArgs[0], out var d) ? d : 30;
                url = $"api/admin/metrics/usage?days={days}";
            }
            else if (cleanName.Equals("operational_metrics", StringComparison.OrdinalIgnoreCase))
            {
                url = "api/admin/metrics/operational";
            }
            else if (cleanName.Equals("audit", StringComparison.OrdinalIgnoreCase))
            {
                var limit = funcArgs.Length > 0 && int.TryParse(funcArgs[0], out var l) ? l : 50;
                url = $"api/admin/audit?pageSize={limit}";
                if (funcArgs.Length > 1)
                    url += $"&action={Uri.EscapeDataString(funcArgs[1])}";
            }
            else if (cleanName.Equals("catalog_search", StringComparison.OrdinalIgnoreCase))
            {
                if (funcArgs.Length == 0)
                    throw new ExecutionException("catalog_search requires a query argument.");
                var limit = funcArgs.Length > 1 && int.TryParse(funcArgs[1], out var l) ? l : 50;
                url = $"api/catalog/search?q={Uri.EscapeDataString(funcArgs[0])}&limit={limit}";
            }
            else if (cleanName.Equals("report_history", StringComparison.OrdinalIgnoreCase))
            {
                if (funcArgs.Length == 0)
                    throw new ExecutionException("report_history requires a report name argument.");
                var reportId = await LookupReportIdAsync(funcArgs[0]);
                url = $"api/reports/{reportId}/history";
            }
            else if (cleanName.Equals("report_dependencies", StringComparison.OrdinalIgnoreCase))
            {
                if (funcArgs.Length == 0)
                    throw new ExecutionException("report_dependencies requires a report name argument.");
                var reportId = await LookupReportIdAsync(funcArgs[0]);
                url = $"api/reports/{reportId}/dependencies";
            }
            else if (cleanName.Equals("share_links", StringComparison.OrdinalIgnoreCase))
            {
                if (funcArgs.Length == 0)
                    throw new ExecutionException("share_links requires a report name argument.");
                var reportId = await LookupReportIdAsync(funcArgs[0]);
                url = $"api/reports/{reportId}/share-links";
            }
            else if (cleanName.Equals("embed_tokens", StringComparison.OrdinalIgnoreCase))
            {
                if (funcArgs.Length == 0)
                    throw new ExecutionException("embed_tokens requires a report name argument.");
                var reportId = await LookupReportIdAsync(funcArgs[0]);
                url = $"api/reports/{reportId}/embed-tokens";
            }
            else if (cleanName.Equals("saved_views", StringComparison.OrdinalIgnoreCase))
            {
                if (funcArgs.Length == 0)
                    throw new ExecutionException("saved_views requires a report name argument.");
                var reportId = await LookupReportIdAsync(funcArgs[0]);
                url = $"api/reports/{reportId}/saved-views";
            }
            else if (cleanName.Equals("alerts", StringComparison.OrdinalIgnoreCase))
            {
                if (funcArgs.Length == 0)
                    throw new ExecutionException("alerts requires a report name argument.");
                var reportId = await LookupReportIdAsync(funcArgs[0]);
                url = $"api/reports/{reportId}/alerts";
            }
            else if (cleanName.Equals("effective_permissions", StringComparison.OrdinalIgnoreCase))
            {
                if (funcArgs.Length == 0)
                    throw new ExecutionException("effective_permissions requires a target argument.");
                string typePart = funcArgs.Length >= 2 ? funcArgs[0].ToUpperInvariant() : "REPORT";
                string valPart = funcArgs.Length >= 2 ? funcArgs[1] : funcArgs[0];
                int idPart = typePart switch
                {
                    "USER" => await LookupUserIdAsync(valPart),
                    "FOLDER" => await LookupFolderIdAsync(valPart),
                    _ => await LookupReportIdAsync(valPart)
                };
                url = $"api/admin/permissions/effective/{typePart.ToLowerInvariant()}/{idPart}";
            }
            else if (cleanName.Equals("protected_data", StringComparison.OrdinalIgnoreCase))
            {
                var limit = funcArgs.Length > 0 && int.TryParse(funcArgs[0], out var l) ? l : 100;
                url = $"api/catalog/protected-data?limit={limit}";
            }
            else if (cleanName.Equals("protected_data_suggestions", StringComparison.OrdinalIgnoreCase))
            {
                var limit = funcArgs.Length > 0 && int.TryParse(funcArgs[0], out var l) ? l : 100;
                url = $"api/catalog/protected-data/suggestions?limit={limit}";
            }
            else if (cleanName.Equals("data_quality_rules", StringComparison.OrdinalIgnoreCase))
            {
                // Job-scoped rather than catalog-wide: rules are enforcement directives bound to the
                // statement that declares them, so "which rules protect this column" is only
                // answerable against the script a given job runs.
                if (funcArgs.Length == 0)
                    throw new ExecutionException("data_quality_rules requires a job name argument.");
                url = $"api/data-quality/rules?jobName={Uri.EscapeDataString(funcArgs[0])}";
            }
            else
            {
                throw new NotSupportedException($"Portal table or function '{cleanName}' is not supported.");
            }

            var json = await SendJsonAsync(HttpMethod.Get, url, null);

            if (json.ValueKind == JsonValueKind.Object
                && json.TryGetProperty("items", out var items)
                && items.ValueKind == JsonValueKind.Array)
            {
                json = items;
            }

            var table = await JsonToTableAsync(json);
            yield return table;
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            throw new NotSupportedException("PORTAL connections do not support INSERT.");

        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult(Enumerable.Empty<string>());
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithCatalogFunction(string tableName, IReadOnlyList<string> arguments) =>
            new PortalDataSource(this, tableName, arguments.ToArray());

        public IDataSource WithTable(string tableName) => new PortalDataSource(this, tableName);
        public ValueTask DisposeAsync()
        {
            if (_ownsHttp) _http.Dispose();
            return ValueTask.CompletedTask;
        }

        // ── Authentication ────────────────────────────────────────────────────────

        private async Task EnsureAuthenticatedAsync()
        {
            if (_accessToken is not null)
            {
                if (_token is null)
                {
                    _token = _accessToken;
                    _http.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
                }
                return;
            }

            // Re-authenticate if no token or within 5 minutes of expiry
            if (_token is not null && DateTime.UtcNow < _tokenExpiry.AddMinutes(-5)) return;

            var req = new { Username = _username, Password = _password };
            HttpResponseMessage resp;
            try { resp = await _http.PostAsJsonAsync("api/auth/login", req); }
            catch (HttpRequestException ex) { throw ConnectionError(ex); }
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync();
                throw new ExecutionException($"Portal login failed ({(int)resp.StatusCode}): {SanitizeBody(body)}");
            }
            var result = await resp.Content.ReadFromJsonAsync<LoginResponse>(_json)
                ?? throw new ExecutionException("Portal login returned empty response.");
            _token = result.Token;
            _tokenExpiry = result.ExpiresAt.ToUniversalTime();
            _http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
        }

        // ── IPortalAdminConnection ─────────────────────────────────────────────────

        public async Task ExecuteAdminStatementAsync(Statement statement, IExecutionContext context)
        {
            await EnsureAuthenticatedAsync();
            switch (statement)
            {
                case ExportPortalConfigurationStatement s: await ExportConfigurationAsync(s, context); break;
                case CreatePortalUserStatement s: await CreateUserAsync(s, context); break;
                case AlterPortalUserStatement s: await AlterUserAsync(s, context); break;
                case DropPortalUserStatement s: await DropUserAsync(s, context); break;
                case RevokePortalTokensStatement s: await RevokeTokensAsync(s, context); break;
                case DisconnectPortalUserStatement s: await DisconnectUserAsync(s, context); break;
                case ShowPortalUsersStatement: await ShowUsersAsync(context); break;
                case ShowActivePortalSessionsStatement s: await ShowActiveSessionsAsync(s, context); break;

                case CreatePortalGroupStatement s: await CreateGroupAsync(s, context); break;
                case DropPortalGroupStatement s: await DropGroupAsync(s, context); break;
                case AddUserToPortalGroupStatement s: await AddUserToGroupAsync(s, context); break;

                // Governed connection catalog — every connector type, not just SMTP.
                case CreateConnectionStatement s: await CreateSharedConnectionAsync(s, context); break;
                case AlterConnectionStatement s: await AlterSharedConnectionAsync(s, context); break;
                case TestConnectionStatement s: await TestSharedConnectionAsync(s, context); break;
                case DropConnectionStatement s: await DropSharedConnectionAsync(s, context); break;
                case ShowConnectionsStatement s: await ShowSharedConnectionsAsync(s, context); break;
                case ShowConnectionConfigStatement s: await ShowSharedConnectionConfigAsync(s, context); break;

                case CreatePortalFolderStatement s: await CreateFolderAsync(s, context); break;
                case AlterPortalFolderStatement s: await AlterFolderAsync(s, context); break;
                case DropPortalFolderStatement s: await DropFolderAsync(s, context); break;
                case GrantPortalPermissionStatement s: await GrantFolderPermissionAsync(s, context); break;
                case RevokePortalPermissionStatement s: await RevokeFolderPermissionAsync(s, context); break;

                case PublishPortalReportStatement s: await PublishReportAsync(s, context); break;
                case AlterPortalReportStatement s: await AlterReportAsync(s, context); break;
                case DropPortalReportStatement s: await DropReportAsync(s, context); break;
                case ShowPortalReportsStatement s: await ShowReportsAsync(s, context); break;
                case ShowPortalReportStatement s: await ShowReportAsync(s, context); break;
                case FavoritePortalReportStatement s: await FavoriteReportAsync(s, context); break;
                case UnfavoritePortalReportStatement s: await UnfavoriteReportAsync(s, context); break;
                case ValidatePortalReportStatement s: await ValidateReportAsync(s, context); break;
                case ShowPortalReportHistoryStatement s: await ShowReportHistoryAsync(s, context); break;
                case ShowPortalReportDependenciesStatement s: await ShowReportDependenciesAsync(s, context); break;
                case CreatePortalShareLinkStatement s: await CreateShareLinkAsync(s, context); break;
                case ShowPortalShareLinksStatement s: await ShowShareLinksAsync(s, context); break;
                case RevokePortalShareLinkStatement s: await RevokeShareLinkAsync(s, context); break;
                case CreatePortalEmbedTokenStatement s: await CreateEmbedTokenAsync(s, context); break;
                case ShowPortalEmbedTokensStatement s: await ShowEmbedTokensAsync(s, context); break;
                case RevokePortalEmbedTokenStatement s: await RevokeEmbedTokenAsync(s, context); break;
                case CreatePortalSavedViewStatement s: await CreateSavedViewAsync(s, context); break;
                case ShowPortalSavedViewsStatement s: await ShowSavedViewsAsync(s, context); break;
                case DropPortalSavedViewStatement s: await DropSavedViewAsync(s, context); break;
                case CreatePortalAlertStatement s: await CreateAlertAsync(s, context); break;
                case AlterPortalAlertStatement s: await AlterAlertAsync(s, context); break;
                case AlterPortalAlertNotificationStatement s: await AlterAlertNotificationAsync(s, context); break;
                case SetPortalAlertEnabledStatement s: await SetAlertEnabledAsync(s, context); break;
                case ShowPortalAlertsStatement s: await ShowAlertsAsync(s, context); break;
                case DropPortalAlertStatement s: await DropAlertAsync(s, context); break;
                case ShowPortalFavoritesStatement s: await ShowFavoritesAsync(s, context); break;
                case ShowPortalRecentReportsStatement s: await ShowRecentReportsAsync(s, context); break;
                case SearchPortalCatalogStatement s: await SearchCatalogAsync(s, context); break;
                case ShowProtectedDataStatement s: await ShowProtectedDataAsync(s, context); break;
                case ShowEffectivePortalPermissionsStatement s: await ShowEffectivePermissionsAsync(s, context); break;
                case ShowPortalUsageMetricsStatement s: await ShowUsageMetricsAsync(s, context); break;
                case ShowPortalOperationalMetricsStatement s: await ShowOperationalMetricsAsync(s, context); break;
                case ShowPortalAuditStatement s: await ShowAuditAsync(s, context); break;

                case CreatePortalRefreshJobStatement s: await CreatePortalRefreshJobAsync(s, context); break;
                case DropPortalRefreshJobStatement s: await DropPortalRefreshJobAsync(s, context); break;
                case RefreshPortalReportStatement s: await RefreshReportAsync(s, context); break;
                case RebuildPortalSnapshotStatement s: await RebuildSnapshotAsync(s, context); break;
                case DropPortalSnapshotStatement s: await DropSnapshotAsync(s, context); break;
                case CreatePortalSubscriptionStatement s: await CreateSubscriptionAsync(s, context); break;
                case AlterPortalSubscriptionStatement s: await AlterSubscriptionAsync(s, context); break;
                case DropPortalSubscriptionStatement s: await DropSubscriptionAsync(s, context); break;

                case AlterPortalDatasetStatement s: await AlterDatasetAsync(s, context); break;
                case RefreshPortalDatasetStatement s: await RefreshDatasetAsync(s, context); break;
                case DropPortalDatasetStatement s: await DropDatasetAsync(s, context); break;
                case GrantPortalDatasetPermissionStatement s: await GrantDatasetPermissionAsync(s, context); break;
                case RevokePortalDatasetPermissionStatement s: await RevokeDatasetPermissionAsync(s, context); break;

                case RestartPortalStatement: await RestartPortalAsync(context); break;
                case ShutdownPortalStatement: await ShutdownPortalAsync(context); break;

                default:
                    throw new ExecutionException(
                        $"Statement type '{statement.GetType().Name}' is not supported inside a PORTAL block.");
            }
        }

        // ── Users ─────────────────────────────────────────────────────────────────

        private async Task CreateUserAsync(CreatePortalUserStatement stmt, IExecutionContext context)
        {
            var isLdap = stmt.Provider is not null
                && stmt.Provider.Equals("LDAP", StringComparison.OrdinalIgnoreCase);
            var (password, isProtected) = stmt.Password is not null
                ? await ResolveRequiredSecretAsync(stmt.Password, context, $"user '{stmt.Username}'")
                : isLdap ? (null, false) : throw new ExecutionException("CREATE USER requires PASSWORD");

            // Idempotent provisioning: a user that already exists is left untouched so the
            // bootstrap script is safe to rerun.
            if (await TryLookupUserIdAsync(stmt.Username) is not null)
            {
                _logger.WriteLine($"User '{stmt.Username}' already exists — skipped.", ConsoleColor.DarkGray);
                return;
            }

            var req = new
            {
                Username = stmt.Username,
                Email = stmt.Email,
                Password = password,
                Role = stmt.Role ?? "Viewer",
                FirstName = stmt.FirstName,
                LastName = stmt.LastName,
                Provider = stmt.Provider
            };
            await CallAsync(HttpMethod.Post, "api/admin/users", req,
                $"User '{stmt.Username}' created.", isProtected);
        }

        private async Task AlterUserAsync(AlterPortalUserStatement stmt, IExecutionContext context)
        {
            var userId = await LookupUserIdAsync(stmt.Username);
            var (password, isProtected) = stmt.NewPassword is not null
                ? await ResolveRequiredSecretAsync(stmt.NewPassword, context, $"user '{stmt.Username}'")
                : (null, false);

            // The update endpoint has no password field and ignores one; the reset endpoint sets it, ends the
            // user's sessions and asks for a new password at the next sign-in.
            if (password is null || stmt.NewEmail is not null || stmt.NewRole is not null || stmt.SetActive is not null)
                await CallAsync(HttpMethod.Put, $"api/admin/users/{userId}",
                    new { Email = stmt.NewEmail, Role = stmt.NewRole, IsActive = stmt.SetActive },
                    $"User '{stmt.Username}' updated.");
            if (password is not null)
                await CallAsync(HttpMethod.Post, $"api/admin/users/{userId}/reset-password", new { NewPassword = password },
                    $"Password of user '{stmt.Username}' changed.", isProtected);
        }

        private async Task DropUserAsync(DropPortalUserStatement stmt, IExecutionContext context)
        {
            var userId = await LookupUserIdAsync(stmt.Username);
            var url = stmt.Cascade ? $"api/admin/users/{userId}?cascade=true" : $"api/admin/users/{userId}";
            await CallAsync(HttpMethod.Delete, url, null,
                $"User '{stmt.Username}' deleted.");
        }

        private async Task RevokeTokensAsync(RevokePortalTokensStatement stmt, IExecutionContext context)
        {
            var userId = await LookupUserIdAsync(stmt.Username);
            await CallAsync(HttpMethod.Post, $"api/admin/users/{userId}/revoke-tokens", null,
                $"Tokens revoked for user '{stmt.Username}'.");
        }

        private async Task DisconnectUserAsync(DisconnectPortalUserStatement stmt, IExecutionContext context)
        {
            var userId = await LookupUserIdAsync(stmt.Username);
            await CallAsync(HttpMethod.Post, $"api/admin/users/{userId}/disconnect", null,
                $"Active sessions disconnected for user '{stmt.Username}'.");
        }

        private async Task ShowUsersAsync(IExecutionContext context)
        {
            var resp = await GetCheckedAsync("api/admin/users");
            var users = await ReadJsonItemsAsync(resp);
            var table = new DataTable();
            table.SetColumns(["Id", "Username", "Email", "FirstName", "LastName", "IsActive", "Roles"]);
            foreach (var u in users)
            {
                var row = new Row(table.Schema);
                row[0] = TryGet(u, "id");
                row[1] = TryGet(u, "username");
                row[2] = TryGet(u, "email");
                row[3] = TryGet(u, "firstName");
                row[4] = TryGet(u, "lastName");
                row[5] = TryGet(u, "isActive");
                row[6] = u.TryGetProperty("roles", out var roles)
                    ? string.Join(", ", roles.EnumerateArray().Select(r => r.GetString()))
                    : null;
                await table.AddRowAsync(row);
            }
            context.LastResultSets.Clear();
            context.LastResultSets.Add(table);
            context.LastResult = table;
        }

        private async Task ShowActiveSessionsAsync(ShowActivePortalSessionsStatement stmt, IExecutionContext context) =>
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, "api/admin/sessions", null), stmt.IntoTable, context);

        // ── Groups ────────────────────────────────────────────────────────────────

        private async Task CreateGroupAsync(CreatePortalGroupStatement stmt, IExecutionContext context)
        {
            if (await TryLookupGroupIdAsync(stmt.Name) is not null)
            {
                _logger.WriteLine($"Group '{stmt.Name}' already exists — skipped.", ConsoleColor.DarkGray);
                return;
            }
            var req = new
            {
                Name = stmt.Name,
                Description = stmt.Description,
                Provider = stmt.Provider,
                AdGroup = stmt.AdGroup
            };
            await CallAsync(HttpMethod.Post, "api/admin/groups", req,
                $"Group '{stmt.Name}' created.");
        }

        private async Task DropGroupAsync(DropPortalGroupStatement stmt, IExecutionContext context)
        {
            var groupId = await LookupGroupIdAsync(stmt.Name);
            var url = stmt.Cascade ? $"api/admin/groups/{groupId}?cascade=true" : $"api/admin/groups/{groupId}";
            await CallAsync(HttpMethod.Delete, url, null,
                $"Group '{stmt.Name}' deleted.");
        }

        private async Task AddUserToGroupAsync(AddUserToPortalGroupStatement stmt, IExecutionContext context)
        {
            // Fail closed on a missing reference rather than passing a generic portal 404 upward.
            var groupId = await LookupGroupIdAsync(stmt.GroupName);
            if (await TryLookupUserIdAsync(stmt.Username) is null)
                throw new ExecutionException(
                    $"Cannot add '{stmt.Username}' to group '{stmt.GroupName}': user does not exist.");

            if (await IsGroupMemberAsync(groupId, stmt.Username))
            {
                _logger.WriteLine(
                    $"User '{stmt.Username}' is already in group '{stmt.GroupName}' — skipped.", ConsoleColor.DarkGray);
                return;
            }

            var req = new { Username = stmt.Username };
            await CallAsync(HttpMethod.Post, $"api/admin/groups/{groupId}/members", req,
                $"User '{stmt.Username}' added to group '{stmt.GroupName}'.");
        }

        private async Task<bool> IsGroupMemberAsync(int groupId, string username)
        {
            var resp = await _http.GetAsync($"api/admin/groups/{groupId}/members");
            if (!resp.IsSuccessStatusCode) return false;
            var members = await resp.Content.ReadFromJsonAsync<List<JsonElement>>(_json) ?? [];
            // The members endpoint serializes Identity's UserName ("userName"); the users endpoint
            // serializes the DTO's Username ("username") — accept either casing.
            return members.Any(m =>
                (TryGetString(m, "userName") ?? TryGetString(m, "username"))
                    ?.Equals(username, StringComparison.OrdinalIgnoreCase) == true);
        }

        private static string? TryGetString(JsonElement element, string property) =>
            element.TryGetProperty(property, out var v) ? v.GetString() : null;

        // ── Governed connection catalog ───────────────────────────────────────────

        /// <summary>
        /// Registers <c>CREATE CONNECTION &lt;name&gt; AS &lt;connector&gt;(...)</c> issued inside an
        /// <c>EXECUTE &lt;portal&gt; BEGIN ... END</c> block as a governed entry in the Portal's
        /// shared-connection catalog. The same statement outside such a block still opens an ordinary
        /// session-local connection — the block is what makes it a remote catalog mutation.
        /// </summary>
        /// <remarks>
        /// Option values are forwarded <b>verbatim and unresolved</b>. A <c>SECRET:name</c> must
        /// reach the catalog as a reference: the catalog stores references and rejects raw values,
        /// so resolving it here would both defeat that rule and copy a credential across the trust
        /// boundary. A literal password is therefore refused by the Portal, not silently stored —
        /// which is the intended behaviour, and why no secret resolution happens on this path.
        /// </remarks>
        private async Task CreateSharedConnectionAsync(CreateConnectionStatement stmt, IExecutionContext context)
        {
            if (string.IsNullOrWhiteSpace(stmt.ConnectionType))
                throw new ExecutionException(
                    $"CREATE CONNECTION {stmt.ConnectionName} on a Portal requires an implementation type: " +
                    $"CREATE CONNECTION {stmt.ConnectionName} AS <connector>(...).");

            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var option in stmt.Options ?? [])
            {
                var value = (await context.EvaluateOperand(option.Value, new Row()))?.ToString();
                if (value is not null) options[option.Key] = value;
            }

            var target = stmt.TargetExpression is null
                ? null
                : (await context.EvaluateOperand(stmt.TargetExpression, new Row()))?.ToString();

            if (context.IsWhatIf)
            {
                _logger.WriteLine(
                    $"WHAT IF: would register shared connection '{stmt.ConnectionName}' ({stmt.ConnectionType}).",
                    ConsoleColor.Yellow);
                return;
            }

            await CallAsync(
                HttpMethod.Put,
                $"api/admin/connections/{Uri.EscapeDataString(stmt.ConnectionName)}",
                new { ConnectorType = stmt.ConnectionType, Target = target, Options = options },
                $"Shared connection '{stmt.ConnectionName}' registered ({stmt.ConnectionType}).");
        }

        private async Task AlterSharedConnectionAsync(AlterConnectionStatement stmt, IExecutionContext context)
        {
            var existing = await SendJsonAsync(
                HttpMethod.Get,
                $"api/admin/connections/{Uri.EscapeDataString(stmt.ConnectionName)}",
                null);

            var connectorType = stmt.ConnectionType ?? TryGetString(existing, "connectorType");
            if (string.IsNullOrWhiteSpace(connectorType))
                throw new ExecutionException(
                    $"ALTER CONNECTION {stmt.ConnectionName} requires an implementation type because the catalog entry has no active definition.");

            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (existing.TryGetProperty("options", out var existingOptions)
                && existingOptions.ValueKind == JsonValueKind.Object)
            {
                foreach (var option in existingOptions.EnumerateObject())
                    options[option.Name] = option.Value.ValueKind == JsonValueKind.String
                        ? option.Value.GetString() ?? string.Empty
                        : option.Value.GetRawText();
            }

            foreach (var option in stmt.Options ?? [])
            {
                var value = (await context.EvaluateOperand(option.Value, new Row()))?.ToString();
                if (value is not null) options[option.Key] = value;
            }

            var target = stmt.TargetExpression is null
                ? TryGetString(existing, "target")
                : (await context.EvaluateOperand(stmt.TargetExpression, new Row()))?.ToString();

            var sensitiveFields = existing.TryGetProperty("sensitiveFields", out var sensitive)
                && sensitive.ValueKind == JsonValueKind.Array
                ? sensitive.EnumerateArray().Select(v => v.GetString()).Where(v => v is not null).ToList()
                : null;

            if (context.IsWhatIf)
            {
                _logger.WriteLine($"WHAT IF: would alter shared connection '{stmt.ConnectionName}'.", ConsoleColor.Yellow);
                return;
            }

            await CallAsync(
                HttpMethod.Put,
                $"api/admin/connections/{Uri.EscapeDataString(stmt.ConnectionName)}",
                new { ConnectorType = connectorType, Target = target, Options = options, SensitiveFields = sensitiveFields },
                $"Shared connection '{stmt.ConnectionName}' altered.");
        }

        private async Task TestSharedConnectionAsync(TestConnectionStatement stmt, IExecutionContext context)
        {
            var result = await SendJsonAsync(
                HttpMethod.Post,
                $"api/admin/connections/{Uri.EscapeDataString(stmt.ConnectionName)}/test",
                null);

            var table = new DataTable();
            table.AddColumn("Layer");
            table.AddColumn("Status");
            table.AddColumn("Detail");
            table.AddColumn("Remedy");

            if (result.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in steps.EnumerateArray())
                {
                    var row = new Row();
                    row["Layer"] = TryGetString(step, "layer");
                    row["Status"] = TryGetString(step, "status")?.ToUpperInvariant();
                    row["Detail"] = TryGetString(step, "detail");
                    row["Remedy"] = TryGetString(step, "remedy") ?? string.Empty;
                    await table.AddRowAsync(row);
                }
            }

            await PublishTableResultAsync(table, stmt.IntoTable, context);
        }

        private async Task DropSharedConnectionAsync(DropConnectionStatement stmt, IExecutionContext context)
        {
            var url = $"api/admin/connections/{Uri.EscapeDataString(stmt.ConnectionName)}";

            if (stmt.IfExists)
            {
                using var probe = await _http.GetAsync(url);
                if (probe.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    _logger.WriteLine(
                        $"Shared connection '{stmt.ConnectionName}' does not exist — skipped.",
                        ConsoleColor.DarkGray);
                    return;
                }
            }

            if (context.IsWhatIf)
            {
                _logger.WriteLine($"WHAT IF: would delete shared connection '{stmt.ConnectionName}'.", ConsoleColor.Yellow);
                return;
            }

            await CallAsync(HttpMethod.Delete, url, null,
                $"Shared connection '{stmt.ConnectionName}' deleted.");
        }

        private async Task ShowSharedConnectionsAsync(ShowConnectionsStatement stmt, IExecutionContext context) =>
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, "api/admin/connections", null), stmt.IntoTable, context);

        private async Task ShowSharedConnectionConfigAsync(ShowConnectionConfigStatement stmt, IExecutionContext context)
        {
            var entry = await SendJsonAsync(
                HttpMethod.Get,
                $"api/admin/connections/{Uri.EscapeDataString(stmt.ConnectionName)}",
                null);

            var table = new DataTable();
            table.AddColumn("Option");
            table.AddColumn("Value");

            async Task AddAsync(string option, object? value)
            {
                var row = new Row();
                row["Option"] = option;
                row["Value"] = value?.ToString() ?? string.Empty;
                await table.AddRowAsync(row);
            }

            await AddAsync("Alias", TryGetString(entry, "alias"));
            await AddAsync("ConnectorType", TryGetString(entry, "connectorType"));
            await AddAsync("Target", TryGetString(entry, "target"));
            await AddAsync("Status", TryGetString(entry, "status"));
            if (entry.TryGetProperty("sensitiveFields", out var sensitiveFields)
                && sensitiveFields.ValueKind == JsonValueKind.Array)
            {
                await AddAsync("SensitiveFields", string.Join(", ",
                    sensitiveFields.EnumerateArray().Select(v => v.GetString()).Where(v => v is not null)));
            }

            if (entry.TryGetProperty("options", out var options)
                && options.ValueKind == JsonValueKind.Object)
            {
                foreach (var option in options.EnumerateObject().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                {
                    await AddAsync(option.Name, option.Value.ValueKind == JsonValueKind.String
                        ? option.Value.GetString()
                        : option.Value.GetRawText());
                }
            }

            await PublishTableResultAsync(table, stmt.IntoTable, context);
        }

        // ── Folders ───────────────────────────────────────────────────────────────

        private async Task CreateFolderAsync(CreatePortalFolderStatement stmt, IExecutionContext context)
        {
            // Parse /Parent/Child into parent lookup + leaf name
            var path = stmt.Path.TrimStart('/');
            var slash = path.LastIndexOf('/');
            string name, parentPath;
            if (slash < 0) { name = path; parentPath = ""; }
            else { name = path[(slash + 1)..]; parentPath = "/" + path[..slash]; }

            if (await TryLookupFolderIdAsync(stmt.Path) is not null)
            {
                _logger.WriteLine($"Folder '{stmt.Path}' already exists — skipped.", ConsoleColor.DarkGray);
                return;
            }

            int? parentId = null;
            if (!string.IsNullOrEmpty(parentPath))
                parentId = await LookupFolderIdAsync(parentPath);

            var req = new { Name = name, ParentId = parentId, OwnerUsername = stmt.CatalogOwner };
            await CallAsync(HttpMethod.Post, "api/folders", req,
                $"Folder '{stmt.Path}' created.");
        }

        private async Task AlterFolderAsync(AlterPortalFolderStatement stmt, IExecutionContext context)
        {
            var folderId = await LookupFolderIdAsync(stmt.Path);
            int? newParentId = stmt.NewParentPath is not null
                ? await LookupFolderIdAsync(stmt.NewParentPath)
                : null;
            var req = new { Name = stmt.NewName, ParentId = newParentId };
            await CallAsync(HttpMethod.Put, $"api/folders/{folderId}", req,
                $"Folder '{stmt.Path}' updated.");
        }

        private async Task DropFolderAsync(DropPortalFolderStatement stmt, IExecutionContext context)
        {
            var folderId = await LookupFolderIdAsync(stmt.Path);
            var url = stmt.Cascade ? $"api/folders/{folderId}?cascade=true" : $"api/folders/{folderId}";
            await CallAsync(HttpMethod.Delete, url, null,
                $"Folder '{stmt.Path}' deleted.");
        }

        private async Task GrantFolderPermissionAsync(GrantPortalPermissionStatement stmt, IExecutionContext context)
        {
            var folderId = await LookupFolderIdAsync(stmt.FolderPath);
            var groupId = await LookupGroupIdAsync(stmt.GroupName);
            var perm = MapFolderPermission(stmt.Permission);
            var req = new { GroupId = groupId, Permission = perm };
            await CallAsync(HttpMethod.Post, $"api/folders/{folderId}/acl", req,
                $"Granted {stmt.Permission} on '{stmt.FolderPath}' to group '{stmt.GroupName}'.");
        }

        private async Task RevokeFolderPermissionAsync(RevokePortalPermissionStatement stmt, IExecutionContext context)
        {
            var folderId = await LookupFolderIdAsync(stmt.FolderPath);
            var groupId = await LookupGroupIdAsync(stmt.GroupName);
            await CallAsync(HttpMethod.Delete, $"api/folders/{folderId}/acl/{groupId}", null,
                $"Revoked {stmt.Permission} on '{stmt.FolderPath}' from group '{stmt.GroupName}'.");
        }

        // ── Reports ───────────────────────────────────────────────────────────────

        private async Task PublishReportAsync(PublishPortalReportStatement stmt, IExecutionContext context)
        {
            var folderId = await LookupFolderIdAsync(stmt.FolderPath);

            // Idempotent: a document already published under this folder/name is left as-is. A
            // pipeline is not in the report lookup, so the Portal's own name check answers for it:
            // a second publish of the same pipeline is refused there with 409 and skipped here.
            var isPipeline = string.Equals(stmt.Kind, "PIPELINE", StringComparison.OrdinalIgnoreCase);
            if (!isPipeline
                && (await TryLookupReportIdAsync($"{stmt.FolderPath.TrimEnd('/')}/{stmt.ReportName}") is not null
                    || await TryLookupReportIdAsync(stmt.ReportName) is not null))
            {
                _logger.WriteLine(
                    $"Report '{stmt.ReportName}' already published in '{stmt.FolderPath}' — skipped.", ConsoleColor.DarkGray);
                return;
            }

            var req = new
            {
                FolderId = folderId,
                Name = stmt.ReportName,
                ScriptPath = stmt.ScriptPath,
                Description = stmt.Description,
                CreatedByUsername = stmt.CatalogOwner,
                Kind = isPipeline ? "Pipeline" : null
            };
            if (isPipeline)
            {
                await PublishPipelineAsync(stmt, req);
                return;
            }
            await CallAsync(HttpMethod.Post, "api/reports", req,
                $"Report '{stmt.ReportName}' published to '{stmt.FolderPath}'.");
        }

        /// <summary>
        /// Publishes a pipeline document. The Portal decides what a second publish under the same
        /// name is: the same content answers 200 and is a replay, so it is skipped; anything else is
        /// a collision, answered 409, and is an error here like any other refusal.
        /// </summary>
        private async Task PublishPipelineAsync(PublishPortalReportStatement stmt, object body)
        {
            HttpResponseMessage resp;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "api/reports")
                {
                    Content = new StringContent(JsonSerializer.Serialize(body, _json), Encoding.UTF8, "application/json")
                };
                await ApplyVersionHeaderAsync(req);
                resp = await MutationGuard.SendAsync(MutationGuard.IsEffectMethod(req.Method) ? EffectKind.Http : null, this,
                    () => _http.SendAsync(req), MutationGuard.HttpConclusion);
            }
            catch (HttpRequestException ex)
            {
                throw ConnectionError(ex);
            }

            if (!resp.IsSuccessStatusCode)
            {
                var bodyText = await resp.Content.ReadAsStringAsync();
                throw new ExecutionException($"Portal API error ({(int)resp.StatusCode} {resp.StatusCode}): {SanitizeBody(bodyText)}");
            }
            if (resp.StatusCode == System.Net.HttpStatusCode.OK)
            {
                _logger.WriteLine(
                    $"Pipeline '{stmt.ReportName}' already published in '{stmt.FolderPath}' — skipped.", ConsoleColor.DarkGray);
                return;
            }
            _logger.WriteLine($"Pipeline '{stmt.ReportName}' published to '{stmt.FolderPath}'.", ConsoleColor.Green);
        }

        private async Task AlterReportAsync(AlterPortalReportStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            int? newFolderId = stmt.NewFolder is not null
                ? await LookupFolderIdAsync(stmt.NewFolder)
                : null;
            var req = new { FolderId = newFolderId, Description = stmt.NewDescription };
            await CallAsync(HttpMethod.Put, $"api/reports/{reportId}", req,
                $"Report '{stmt.ReportName}' updated.");
        }

        private async Task DropReportAsync(DropPortalReportStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            var url = stmt.Cascade ? $"api/reports/{reportId}?cascade=true" : $"api/reports/{reportId}";
            await CallAsync(HttpMethod.Delete, url, null,
                $"Report '{stmt.ReportName}' deleted.");
        }

        private async Task ShowReportsAsync(ShowPortalReportsStatement stmt, IExecutionContext context)
        {
            string url = "api/admin/reports";
            if (stmt.FolderPath is not null)
            {
                var folderId = await LookupFolderIdAsync(stmt.FolderPath);
                url = $"api/folders/{folderId}/reports";
            }

            var resp = await GetCheckedAsync(url);
            var reports = await resp.Content.ReadFromJsonAsync<List<JsonElement>>(_json) ?? [];
            var table = new DataTable();
            table.SetColumns(["Id", "Name", "Description", "FolderPath", "ScriptPath", "UpdatedAt"]);
            foreach (var r in reports)
            {
                var row = new Row(table.Schema);
                row[0] = TryGet(r, "id");
                row[1] = TryGet(r, "name");
                row[2] = TryGet(r, "description");
                row[3] = TryGet(r, "folderPath") ?? TryGet(r, "folder");
                row[4] = TryGet(r, "scriptPath");
                row[5] = TryGet(r, "updatedAt");
                await table.AddRowAsync(row);
            }
            context.LastResultSets.Clear();
            context.LastResultSets.Add(table);
            context.LastResult = table;
        }

        private async Task ShowReportAsync(ShowPortalReportStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/reports/{reportId}", null), stmt.IntoTable, context);
        }

        private async Task FavoriteReportAsync(FavoritePortalReportStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            if (!string.IsNullOrWhiteSpace(stmt.Username))
            {
                var userId = await LookupUserIdAsync(stmt.Username);
                await CallAsync(HttpMethod.Post, $"api/admin/users/{userId}/favorites/{reportId}", null,
                    $"Report '{stmt.ReportName}' favorited for user '{stmt.Username}'.");
                return;
            }

            await CallAsync(HttpMethod.Post, $"api/reports/{reportId}/favorite", null,
                $"Report '{stmt.ReportName}' favorited.");
        }

        private async Task UnfavoriteReportAsync(UnfavoritePortalReportStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            if (!string.IsNullOrWhiteSpace(stmt.Username))
            {
                var userId = await LookupUserIdAsync(stmt.Username);
                await CallAsync(HttpMethod.Delete, $"api/admin/users/{userId}/favorites/{reportId}", null,
                    $"Report '{stmt.ReportName}' unfavorited for user '{stmt.Username}'.");
                return;
            }

            await CallAsync(HttpMethod.Delete, $"api/reports/{reportId}/favorite", null,
                $"Report '{stmt.ReportName}' unfavorited.");
        }

        private async Task ValidateReportAsync(ValidatePortalReportStatement stmt, IExecutionContext context)
        {
            var json = await SendJsonAsync(HttpMethod.Post, "api/reports/validate", new { ScriptPath = stmt.ScriptPath });
            await PublishJsonResultAsync(json, stmt.IntoTable, context);
        }

        private async Task ShowReportHistoryAsync(ShowPortalReportHistoryStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/reports/{reportId}/history", null), stmt.IntoTable, context);
        }

        private async Task ShowReportDependenciesAsync(ShowPortalReportDependenciesStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/reports/{reportId}/dependencies", null), stmt.IntoTable, context);
        }

        private async Task CreateShareLinkAsync(CreatePortalShareLinkStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            var json = await SendJsonAsync(HttpMethod.Post, $"api/reports/{reportId}/share-links", new { Name = stmt.Name, ExpiresAt = stmt.ExpiresAt });
            await PublishJsonResultAsync(json, stmt.IntoTable, context);
        }

        private async Task ShowShareLinksAsync(ShowPortalShareLinksStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/reports/{reportId}/share-links", null), stmt.IntoTable, context);
        }

        private async Task RevokeShareLinkAsync(RevokePortalShareLinkStatement stmt, IExecutionContext context)
        {
            var (reportId, linkId) = await LookupReportTokenIdByNameAsync("share-links", RequireReportName(stmt.ReportName), stmt.Name, "share link");
            await CallAsync(HttpMethod.Delete, $"api/reports/{reportId}/share-links/by-id/{linkId}", null,
                $"Share link '{stmt.Name}' revoked.");
        }

        private async Task CreateEmbedTokenAsync(CreatePortalEmbedTokenStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            var json = await SendJsonAsync(HttpMethod.Post, $"api/reports/{reportId}/embed-tokens", new { Name = stmt.Name, ExpiresAt = stmt.ExpiresAt });
            await PublishJsonResultAsync(json, stmt.IntoTable, context);
        }

        private async Task ShowEmbedTokensAsync(ShowPortalEmbedTokensStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/reports/{reportId}/embed-tokens", null), stmt.IntoTable, context);
        }

        private async Task RevokeEmbedTokenAsync(RevokePortalEmbedTokenStatement stmt, IExecutionContext context)
        {
            var (reportId, tokenId) = await LookupReportTokenIdByNameAsync("embed-tokens", RequireReportName(stmt.ReportName), stmt.Name, "embed token");
            await CallAsync(HttpMethod.Delete, $"api/reports/{reportId}/embed-tokens/by-id/{tokenId}", null,
                $"Embed token '{stmt.Name}' revoked.");
        }

        private async Task CreateSavedViewAsync(CreatePortalSavedViewStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            var state = new ResolvedReportState();
            foreach (var parameter in stmt.Parameters)
            {
                var name = "@" + parameter.Name.TrimStart('@');
                if (!state.Parameters.TryAdd(name, ReportStateValue.FromString(parameter.Value)))
                    throw new ExecutionException($"Saved view repeats parameter '{name}'.");
            }
            var json = await SendJsonAsync(HttpMethod.Post, $"api/reports/{reportId}/saved-views", new
            {
                Name = stmt.Name,
                StateJson = state.ToJson(),
                IsDefault = stmt.IsDefault
            });
            await PublishJsonResultAsync(json, stmt.IntoTable, context);
        }

        private async Task ShowSavedViewsAsync(ShowPortalSavedViewsStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/reports/{reportId}/saved-views", null), stmt.IntoTable, context);
        }

        private async Task DropSavedViewAsync(DropPortalSavedViewStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            var viewId = await LookupNamedChildIdAsync($"api/reports/{reportId}/saved-views", stmt.Name, "saved view");
            await CallAsync(HttpMethod.Delete, $"api/reports/{reportId}/saved-views/{viewId}", null,
                $"Saved view '{stmt.Name}' dropped for report '{stmt.ReportName}'.");
        }

        private async Task CreateAlertAsync(CreatePortalAlertStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            var request = new
            {
                Name = stmt.Name,
                VisualName = stmt.VisualName,
                Operator = stmt.Operator,
                Threshold = stmt.Threshold,
                DisplayName = stmt.Metadata.DisplayName,
                Description = stmt.Metadata.Description,
                Options = stmt.Metadata.Options
            };
            var existing = await TryLookupAlertAsync(reportId, stmt.Name);
            JsonElement json;
            if (existing is null)
            {
                json = await SendJsonAsync(HttpMethod.Post, $"api/reports/{reportId}/alerts", request);
            }
            else if (AlertMatches(existing.Value, stmt))
            {
                json = existing.Value;
                _logger.WriteLine(
                    $"Alert '{stmt.Name}' for report '{stmt.ReportName}' already matches - skipped.",
                    ConsoleColor.DarkGray);
            }
            else
            {
                json = await SendJsonAsync(
                    HttpMethod.Put,
                    $"api/reports/{reportId}/alerts/{TryGet(existing.Value, "id")}",
                    request);
            }
            await PublishJsonResultAsync(json, null, context);
        }

        private async Task AlterAlertAsync(AlterPortalAlertStatement stmt, IExecutionContext context)
        {
            var alert = await LookupAlertByNameAsync(stmt.Name);
            var json = await SendJsonAsync(
                HttpMethod.Put,
                $"api/alerts/{TryGet(alert, "id")}",
                new
                {
                    DisplayName = stmt.Metadata.DisplayName,
                    Description = stmt.Metadata.Description,
                    Options = stmt.Metadata.Options
                });
            await PublishJsonResultAsync(json, null, context);
        }

        private async Task AlterAlertNotificationAsync(AlterPortalAlertNotificationStatement stmt, IExecutionContext context)
        {
            var alert = await LookupAlertByNameAsync(stmt.AlertName);
            var alertId = TryGet(alert, "id");
            var req = new
            {
                OrchestratorAlias = stmt.Notification.OrchestratorAlias,
                NotificationName = stmt.Notification.NotificationName
            };
            if (stmt.Action == PortalAlertAttachmentAction.Add)
            {
                var json = await SendJsonAsync(HttpMethod.Post, $"api/alerts/{alertId}/notifications", req);
                await PublishJsonResultAsync(json, null, context);
                return;
            }

            await CallAsync(
                HttpMethod.Delete,
                $"api/alerts/{alertId}/notifications/{Uri.EscapeDataString(stmt.Notification.OrchestratorAlias)}/{Uri.EscapeDataString(stmt.Notification.NotificationName)}",
                null,
                $"Notification '{stmt.Notification}' removed from alert '{stmt.AlertName}'.");
        }

        private async Task SetAlertEnabledAsync(SetPortalAlertEnabledStatement stmt, IExecutionContext context)
        {
            var alert = await LookupAlertByNameAsync(stmt.Name);
            var json = await SendJsonAsync(
                HttpMethod.Put,
                $"api/alerts/{TryGet(alert, "id")}",
                new { IsActive = stmt.IsEnabled });
            await PublishJsonResultAsync(json, null, context);
        }

        private async Task ShowAlertsAsync(ShowPortalAlertsStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/reports/{reportId}/alerts", null), stmt.IntoTable, context);
        }

        private async Task DropAlertAsync(DropPortalAlertStatement stmt, IExecutionContext context)
        {
            var existing = await TryLookupAlertByNameAsync(stmt.Name);
            if (existing is null)
            {
                if (stmt.IfExists)
                {
                    _logger.WriteLine($"Alert '{stmt.Name}' does not exist - skipped.", ConsoleColor.DarkGray);
                    return;
                }
                throw new ExecutionException($"Portal alert '{stmt.Name}' not found.");
            }

            await CallAsync(HttpMethod.Delete, $"api/alerts/{TryGet(existing.Value, "id")}", null,
                $"Alert '{stmt.Name}' dropped.");
        }

        private async Task ShowFavoritesAsync(ShowPortalFavoritesStatement stmt, IExecutionContext context)
        {
            var limit = stmt.Limit ?? 50;
            var url = string.IsNullOrWhiteSpace(stmt.Username)
                ? $"api/catalog/favorites?limit={limit}"
                : $"api/admin/users/{await LookupUserIdAsync(stmt.Username)}/favorites?limit={limit}";
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, url, null), stmt.IntoTable, context);
        }

        private async Task ShowRecentReportsAsync(ShowPortalRecentReportsStatement stmt, IExecutionContext context)
        {
            var limit = stmt.Limit ?? 20;
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/catalog/recent?limit={limit}", null), stmt.IntoTable, context);
        }

        private async Task SearchCatalogAsync(SearchPortalCatalogStatement stmt, IExecutionContext context)
        {
            var limit = stmt.Limit ?? 50;
            var query = Uri.EscapeDataString(stmt.Query);
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/catalog/search?q={query}&limit={limit}", null), stmt.IntoTable, context);
        }

        private async Task ShowProtectedDataAsync(ShowProtectedDataStatement stmt, IExecutionContext context)
        {
            var limit = stmt.Limit ?? 100;
            var path = stmt.Suggestions ? "api/catalog/protected-data/suggestions" : "api/catalog/protected-data";
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"{path}?limit={limit}", null), stmt.IntoTable, context);
        }

        private async Task ShowEffectivePermissionsAsync(ShowEffectivePortalPermissionsStatement stmt, IExecutionContext context)
        {
            var targetType = stmt.TargetType.ToUpperInvariant();
            string url = targetType switch
            {
                "USER" => $"api/admin/permissions/effective/user/{await LookupUserIdAsync(stmt.Target)}",
                "REPORT" => $"api/admin/permissions/effective/report/{await LookupReportIdAsync(stmt.Target)}",
                "FOLDER" => $"api/admin/permissions/effective/folder/{await LookupFolderIdAsync(stmt.Target)}",
                _ => throw new ExecutionException($"Unsupported effective permissions target type '{stmt.TargetType}'.")
            };
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, url, null), stmt.IntoTable, context);
        }

        private async Task ShowUsageMetricsAsync(ShowPortalUsageMetricsStatement stmt, IExecutionContext context)
        {
            var days = stmt.Days ?? 30;
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, $"api/admin/metrics/usage?days={days}", null), stmt.IntoTable, context);
        }

        private async Task ShowOperationalMetricsAsync(ShowPortalOperationalMetricsStatement stmt, IExecutionContext context) =>
            await PublishJsonResultAsync(await SendJsonAsync(HttpMethod.Get, "api/admin/metrics/operational", null), stmt.IntoTable, context);

        private async Task ShowAuditAsync(ShowPortalAuditStatement stmt, IExecutionContext context)
        {
            var limit = stmt.Limit ?? 50;
            var url = $"api/admin/audit?pageSize={limit}";
            if (!string.IsNullOrWhiteSpace(stmt.Action))
                url += $"&action={Uri.EscapeDataString(stmt.Action)}";

            var json = await SendJsonAsync(HttpMethod.Get, url, null);
            if (json.ValueKind == JsonValueKind.Object
                && json.TryGetProperty("items", out var items)
                && items.ValueKind == JsonValueKind.Array)
            {
                await PublishJsonResultAsync(items.Clone(), stmt.IntoTable, context);
                return;
            }

            await PublishJsonResultAsync(json, stmt.IntoTable, context);
        }

        // ── Refresh Jobs ──────────────────────────────────────────────────────────

        private async Task CreatePortalRefreshJobAsync(CreatePortalRefreshJobStatement stmt, IExecutionContext context)
        {
            var req = new
            {
                ReportName = stmt.ReportName,
                Schedule = stmt.Schedule,
                OrchestratorAlias = stmt.OrchestratorAlias
            };
            await CallAsync(HttpMethod.Post, "api/subscriptions/refresh-jobs", req,
                $"Refresh job for report '{stmt.ReportName}' created.");
        }

        private async Task DropPortalRefreshJobAsync(DropPortalRefreshJobStatement stmt, IExecutionContext context)
        {
            var encoded = Uri.EscapeDataString(stmt.ReportName);
            await CallAsync(HttpMethod.Delete, $"api/subscriptions/refresh-jobs/{encoded}", null,
                $"Refresh job for report '{stmt.ReportName}' deleted.");
        }

        // ── Refresh & Snapshots ────────────────────────────────────────────────────

        private async Task RefreshReportAsync(RefreshPortalReportStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            await CallAsync(HttpMethod.Post, $"api/reports/{reportId}/refresh", null,
                $"Refresh queued for report '{stmt.ReportName}'.");
        }

        private async Task RebuildSnapshotAsync(RebuildPortalSnapshotStatement stmt, IExecutionContext context)
        {
            var reportId = await LookupReportIdAsync(stmt.ReportName);
            await CallAsync(HttpMethod.Post, $"api/reports/{reportId}/refresh", null,
                $"Snapshot rebuild queued for report '{stmt.ReportName}'.");
        }

        private Task DropSnapshotAsync(DropPortalSnapshotStatement stmt, IExecutionContext context)
        {
            throw new ExecutionException(
                $"DROP SNAPSHOT '{stmt.ReportName}': no portal endpoint exists for this operation. " +
                "Use REBUILD SNAPSHOT to replace the snapshot, or remove it manually via the portal UI.");
        }

        // ── Subscriptions ────────────────────────────────────────────────────────

        private async Task CreateSubscriptionAsync(CreatePortalSubscriptionStatement stmt, IExecutionContext context)
        {
            if (stmt.Format == PortalSubscriptionFormat.Both)
                throw new ExecutionException("Remote CREATE SUBSCRIPTION FORMAT BOTH is not supported by the portal API yet. Create separate PDF and CSV subscriptions.");
            if (stmt.IsGroup)
                throw new ExecutionException("Remote CREATE SUBSCRIPTION DELIVER TO GROUP is not supported by the portal API yet. Create per-recipient subscriptions.");

            var reportId = await LookupReportIdAsync(stmt.ReportPath);
            var parameters = BuildParameterDictionary(stmt.Parameters);
            var schedule = stmt.OnRefresh ? "Daily" : stmt.Schedule;
            var createRequest = new
            {
                ReportId = reportId,
                Name = stmt.Name,
                Schedule = schedule,
                Format = FormatSubscription(stmt.Format),
                SmtpAlias = stmt.SmtpAlias,
                RecipientEmail = stmt.Recipient,
                AtTime = (string?)null,
                Parameters = parameters
            };
            var existing = await TryLookupSubscriptionAsync(reportId, stmt.Name, stmt.Recipient);
            JsonElement json;
            if (existing is null)
            {
                json = await SendJsonAsync(HttpMethod.Post, "api/subscriptions", createRequest);
                if (stmt.OnRefresh || !stmt.IsActive)
                {
                    json = await SendJsonAsync(HttpMethod.Put, $"api/subscriptions/{TryGet(json, "id")}", new
                    {
                        Schedule = schedule,
                        DeliverOnRefresh = stmt.OnRefresh,
                        Format = FormatSubscription(stmt.Format),
                        SmtpAlias = stmt.SmtpAlias,
                        Recipients = stmt.Recipient,
                        IsActive = stmt.IsActive,
                        Parameters = parameters
                    });
                }
            }
            else if (SubscriptionMatches(existing.Value, stmt, schedule, parameters))
            {
                json = existing.Value;
                _logger.WriteLine(
                    $"Subscription '{stmt.Name ?? stmt.ReportPath}' already matches — skipped.",
                    ConsoleColor.DarkGray);
            }
            else
            {
                json = await SendJsonAsync(HttpMethod.Put, $"api/subscriptions/{TryGet(existing.Value, "id")}", new
                {
                    Name = stmt.Name,
                    Schedule = schedule,
                    DeliverOnRefresh = stmt.OnRefresh,
                    Format = FormatSubscription(stmt.Format),
                    SmtpAlias = stmt.SmtpAlias,
                    Recipients = stmt.Recipient,
                    IsActive = stmt.IsActive,
                    Parameters = parameters
                });
            }
            await PublishJsonResultAsync(json, null, context);
        }

        private async Task AlterSubscriptionAsync(AlterPortalSubscriptionStatement stmt, IExecutionContext context)
        {
            if (stmt.NewFormat == PortalSubscriptionFormat.Both)
                throw new ExecutionException("Remote ALTER SUBSCRIPTION FORMAT BOTH is not supported by the portal API yet. Use PDF or CSV.");

            var req = new
            {
                Schedule = stmt.NewSchedule,
                IsActive = stmt.SetActive,
                Format = stmt.NewFormat is null ? null : FormatSubscription(stmt.NewFormat.Value),
                SmtpAlias = stmt.NewSmtpAlias,
                Parameters = stmt.Parameters is null ? null : BuildParameterDictionary(stmt.Parameters)
            };
            var json = await SendJsonAsync(HttpMethod.Put, $"api/subscriptions/{stmt.SubscriptionId}", req);
            await PublishJsonResultAsync(json, null, context);
        }

        private async Task DropSubscriptionAsync(DropPortalSubscriptionStatement stmt, IExecutionContext context)
        {
            await CallAsync(HttpMethod.Delete, $"api/subscriptions/{stmt.SubscriptionId}", null,
                $"Subscription {stmt.SubscriptionId} dropped.");
        }

        // ── Datasets ──────────────────────────────────────────────────────────────

        private async Task AlterDatasetAsync(AlterPortalDatasetStatement stmt, IExecutionContext context)
        {
            var datasetId = await LookupDatasetIdAsync(stmt.DatasetName, stmt.FolderPath);
            var req = new { AccessLevel = stmt.AccessLevel, Ttl = stmt.Ttl };
            // The portal exposes PATCH (not PUT) for dataset metadata updates.
            await CallAsync(HttpMethod.Patch, $"api/datasets/{datasetId}", req,
                $"Dataset '{stmt.DatasetName}' updated.");
        }

        private async Task RefreshDatasetAsync(RefreshPortalDatasetStatement stmt, IExecutionContext context)
        {
            var datasetId = await LookupDatasetIdAsync(stmt.DatasetName, stmt.FolderPath);
            await CallAsync(HttpMethod.Post, $"api/datasets/{datasetId}/refresh", null,
                $"Refresh queued for dataset '{stmt.DatasetName}'.");
        }

        private async Task DropDatasetAsync(DropPortalDatasetStatement stmt, IExecutionContext context)
        {
            var datasetId = await LookupDatasetIdAsync(stmt.DatasetName, stmt.FolderPath);
            await CallAsync(HttpMethod.Delete, $"api/datasets/{datasetId}", null,
                $"Dataset '{stmt.DatasetName}' deleted.");
        }

        private async Task GrantDatasetPermissionAsync(GrantPortalDatasetPermissionStatement stmt, IExecutionContext context)
        {
            var datasetId = await LookupDatasetIdAsync(stmt.DatasetName, stmt.FolderPath);
            var groupId = await LookupGroupIdAsync(stmt.GroupName);
            var req = new { GroupId = groupId, Permission = stmt.Permission.ToString() };
            await CallAsync(HttpMethod.Post, $"api/datasets/{datasetId}/acl", req,
                $"Granted {stmt.Permission} on dataset '{stmt.DatasetName}' to group '{stmt.GroupName}'.");
        }

        private async Task RevokeDatasetPermissionAsync(RevokePortalDatasetPermissionStatement stmt, IExecutionContext context)
        {
            var datasetId = await LookupDatasetIdAsync(stmt.DatasetName, stmt.FolderPath);
            var groupId = await LookupGroupIdAsync(stmt.GroupName);
            await CallAsync(HttpMethod.Delete, $"api/datasets/{datasetId}/acl/{groupId}", null,
                $"Revoked {stmt.Permission} on dataset '{stmt.DatasetName}' from group '{stmt.GroupName}'.");
        }

        // ── Configuration export (P1.7) ──────────────────────────────────────────

        /// <summary>EXPORT PORTAL CONFIGURATION TO '&lt;file&gt;' — fetches the admin-only bootstrap
        /// script (secrets replaced by ${...} placeholders, summary appended) and writes it to a
        /// path-guarded local file. Script extensions (.etlsql/.sql) are write-blocked by the
        /// engine's control-plane protection — export to a data extension such as .txt and rename
        /// when placing the reviewed script into source control.</summary>
        private async Task ExportConfigurationAsync(
            ExportPortalConfigurationStatement stmt, IExecutionContext context)
        {
            HttpResponseMessage resp;
            try { resp = await _http.GetAsync("api/admin/configuration/export"); }
            catch (HttpRequestException ex)
            {
                throw ConnectionError(ex);
            }

            using var _ = resp;
            if (!resp.IsSuccessStatusCode)
            {
                var bodyText = await resp.Content.ReadAsStringAsync();
                throw new ExecutionException(
                    $"Portal API error ({(int)resp.StatusCode} {resp.StatusCode}): {SanitizeBody(bodyText)}");
            }

            var script = await resp.Content.ReadAsStringAsync();
            var targetPath = context.ResolvePath(stmt.TargetPath);
            await MutationGuard.LocalFileAsync("EXPORT PORTAL CONFIGURATION", () => File.WriteAllTextAsync(targetPath, script));
            _logger.WriteLine(
                $"Portal configuration exported to '{targetPath}' ({script.Length:N0} characters). " +
                "Review the REQUIRED SECRETS header and export summary before replaying.",
                ConsoleColor.Green);
        }

        // ── Deterministic import: dry-run plan + secret guard (P1.9) ──────────────

        /// <summary>
        /// Read-only dry-run for <c>SET WHAT_IF ON</c>: validates references and required secrets
        /// (throwing to fail closed when one is missing) and reports a create/skip plan, all without
        /// mutating the portal. Returns null for statements outside the bootstrap set so the engine
        /// logs a generic message.
        /// </summary>
        public async Task<string?> PlanAdminStatementAsync(Statement statement, IExecutionContext context)
        {
            await EnsureAuthenticatedAsync();
            switch (statement)
            {
                case CreatePortalGroupStatement s:
                    if (await TryLookupGroupIdAsync(s.Name) is not null || _plannedGroups.Contains(s.Name))
                        return $"WHAT IF: group '{s.Name}' already exists — would skip.";
                    _plannedGroups.Add(s.Name);
                    return $"WHAT IF: would create group '{s.Name}'.";

                case CreatePortalUserStatement s:
                    if (s.Password is not null)
                        await ResolveRequiredSecretAsync(s.Password, context, $"user '{s.Username}'");
                    if (await TryLookupUserIdAsync(s.Username) is not null || _plannedUsers.Contains(s.Username))
                        return $"WHAT IF: user '{s.Username}' already exists — would skip.";
                    _plannedUsers.Add(s.Username);
                    return $"WHAT IF: would create user '{s.Username}' (role {s.Role ?? "Viewer"}).";

                case AddUserToPortalGroupStatement s:
                    {
                        var gid = await TryLookupGroupIdAsync(s.GroupName);
                        if (gid is null && !_plannedGroups.Contains(s.GroupName))
                            throw new ExecutionException(
                                $"Cannot add '{s.Username}' to group '{s.GroupName}': group does not exist.");
                        var uid = await TryLookupUserIdAsync(s.Username);
                        if (uid is null && !_plannedUsers.Contains(s.Username))
                            throw new ExecutionException(
                                $"Cannot add '{s.Username}' to group '{s.GroupName}': user does not exist.");
                        return gid is not null && uid is not null && await IsGroupMemberAsync(gid.Value, s.Username)
                            ? $"WHAT IF: '{s.Username}' already in group '{s.GroupName}' — would skip."
                            : $"WHAT IF: would add '{s.Username}' to group '{s.GroupName}'.";
                    }

                case CreatePortalFolderStatement s:
                    if (await TryLookupFolderIdAsync(s.Path) is not null || _plannedFolders.Contains(s.Path))
                        return $"WHAT IF: folder '{s.Path}' already exists — would skip.";
                    _plannedFolders.Add(s.Path);
                    return $"WHAT IF: would create folder '{s.Path}'.";

                case GrantPortalPermissionStatement s:
                    if (!_plannedFolders.Contains(s.FolderPath) && await TryLookupFolderIdAsync(s.FolderPath) is null)
                        throw new ExecutionException(
                            $"Cannot grant on folder '{s.FolderPath}': folder does not exist.");
                    if (!_plannedGroups.Contains(s.GroupName) && await TryLookupGroupIdAsync(s.GroupName) is null)
                        throw new ExecutionException(
                            $"Cannot grant on folder '{s.FolderPath}': group '{s.GroupName}' does not exist.");
                    return $"WHAT IF: would grant {s.Permission} on folder '{s.FolderPath}' to group '{s.GroupName}'.";

                case CreateConnectionStatement s:
                    {
                        // No secret resolution here either: the catalog stores SECRET: references,
                        // so a dry run must not reach into the secret store to prove a value exists.
                        using var probe = await _http.GetAsync(
                            $"api/admin/connections/{Uri.EscapeDataString(s.ConnectionName)}");
                        return probe.StatusCode == System.Net.HttpStatusCode.NotFound
                            ? $"WHAT IF: would register shared connection '{s.ConnectionName}' ({s.ConnectionType})."
                            : $"WHAT IF: shared connection '{s.ConnectionName}' exists — would update it ({s.ConnectionType}).";
                    }

                case DropConnectionStatement s:
                    {
                        using var probe = await _http.GetAsync(
                            $"api/admin/connections/{Uri.EscapeDataString(s.ConnectionName)}");
                        if (probe.StatusCode != System.Net.HttpStatusCode.NotFound)
                            return $"WHAT IF: would delete shared connection '{s.ConnectionName}'.";
                        return s.IfExists
                            ? $"WHAT IF: shared connection '{s.ConnectionName}' does not exist — would skip."
                            : throw new ExecutionException(
                                $"Cannot drop shared connection '{s.ConnectionName}': it does not exist.");
                    }

                case PublishPortalReportStatement s:
                    {
                        var folderPlanned = _plannedFolders.Contains(s.FolderPath);
                        if (!folderPlanned && await TryLookupFolderIdAsync(s.FolderPath) is null)
                            throw new ExecutionException(
                                $"Cannot publish '{s.ReportName}': folder '{s.FolderPath}' does not exist.");
                        var fullPath = $"{s.FolderPath.TrimEnd('/')}/{s.ReportName}";
                        var exists = _plannedReports.Contains(fullPath)
                            || (!folderPlanned && (await TryLookupReportIdAsync(fullPath) is not null
                                || await TryLookupReportIdAsync(s.ReportName) is not null));
                        if (exists)
                            return $"WHAT IF: report '{s.ReportName}' already published in '{s.FolderPath}' — would skip.";
                        _plannedReports.Add(fullPath);
                        _plannedReports.Add(s.ReportName);
                        return $"WHAT IF: would publish report '{s.ReportName}' to '{s.FolderPath}'.";
                    }

                case CreatePortalAlertStatement s:
                    {
                        if (_plannedReports.Contains(s.ReportName))
                        {
                            _plannedAlerts.Add(s.Name);
                            return $"WHAT IF: would create alert '{s.Name}' for report '{s.ReportName}'.";
                        }
                        var reportId = await LookupReportIdAsync(s.ReportName);
                        var existing = await TryLookupAlertAsync(reportId, s.Name);
                        return existing is null
                            ? $"WHAT IF: would create alert '{s.Name}' for report '{s.ReportName}'."
                            : AlertMatches(existing.Value, s)
                                ? $"WHAT IF: alert '{s.Name}' for report '{s.ReportName}' already matches - would skip."
                                : $"WHAT IF: would update alert '{s.Name}' for report '{s.ReportName}'.";
                    }

                case AlterPortalAlertStatement s:
                    if (!_plannedAlerts.Contains(s.Name)) _ = await LookupAlertByNameAsync(s.Name);
                    return $"WHAT IF: would update alert '{s.Name}'.";

                case AlterPortalAlertNotificationStatement s:
                    if (!_plannedAlerts.Contains(s.AlertName)) _ = await LookupAlertByNameAsync(s.AlertName);
                    return s.Action == PortalAlertAttachmentAction.Add
                        ? $"WHAT IF: would attach notification '{s.Notification}' to alert '{s.AlertName}'."
                        : $"WHAT IF: would remove notification '{s.Notification}' from alert '{s.AlertName}'.";

                case SetPortalAlertEnabledStatement s:
                    if (!_plannedAlerts.Contains(s.Name)) _ = await LookupAlertByNameAsync(s.Name);
                    return $"WHAT IF: would {(s.IsEnabled ? "enable" : "disable")} alert '{s.Name}'.";

                case CreatePortalSubscriptionStatement s:
                    {
                        if (s.Format == PortalSubscriptionFormat.Both)
                            throw new ExecutionException(
                                "Remote CREATE SUBSCRIPTION FORMAT BOTH is not supported by the portal API yet.");
                        if (s.IsGroup)
                            throw new ExecutionException(
                                "Remote CREATE SUBSCRIPTION DELIVER TO GROUP is not supported by the portal API yet.");
                        if (_plannedReports.Contains(s.ReportPath))
                            return $"WHAT IF: would create subscription '{s.Name ?? s.ReportPath}' for '{s.Recipient}'.";
                        var reportId = await LookupReportIdAsync(s.ReportPath);
                        var existing = await TryLookupSubscriptionAsync(reportId, s.Name, s.Recipient);
                        var schedule = s.OnRefresh ? "Daily" : s.Schedule;
                        var parameters = BuildParameterDictionary(s.Parameters);
                        return existing is null
                            ? $"WHAT IF: would create subscription '{s.Name ?? s.ReportPath}' for '{s.Recipient}'."
                            : SubscriptionMatches(existing.Value, s, schedule, parameters)
                                ? $"WHAT IF: subscription '{s.Name ?? s.ReportPath}' for '{s.Recipient}' already matches — would skip."
                                : $"WHAT IF: would update subscription '{s.Name ?? s.ReportPath}' for '{s.Recipient}'.";
                    }

                case AlterPortalUserStatement s:
                    if (s.NewPassword is not null)
                        await ResolveRequiredSecretAsync(s.NewPassword, context, $"user '{s.Username}'");
                    return _plannedUsers.Contains(s.Username) || await TryLookupUserIdAsync(s.Username) is not null
                        ? $"WHAT IF: would update user '{s.Username}'."
                        : throw new ExecutionException($"Cannot alter user '{s.Username}': user does not exist.");

                default:
                    return null;
            }
        }

        /// <summary>True when a value is still an unsubstituted <c>${PLACEHOLDER}</c> from an
        /// exported bootstrap script.</summary>
        private static bool IsUnresolvedSecretPlaceholder(string? value) =>
            value is not null
            && value.StartsWith("${", StringComparison.Ordinal)
            && value.EndsWith("}", StringComparison.Ordinal);

        /// <summary>Evaluates a secret expression and fails closed if it is still an
        /// unsubstituted <c>${...}</c> placeholder — the placeholder is never sent to the portal.</summary>
        private static async Task<(string? Password, bool IsProtected)> ResolveRequiredSecretAsync(
            Expression expr, IExecutionContext context, string label)
        {
            var (value, isProtected) = await context.EvaluateAccountPassword(expr, new Row());
            if (IsUnresolvedSecretPlaceholder(value))
                throw new ExecutionException(
                    $"Required secret for {label} was not provided — replace the {value} placeholder " +
                    "with the real secret (or an environment/secret reference) before importing.");
            // A user password is sent to the Portal as is. An unresolved SECRET: reference would become
            // the account's literal password: a guessable string, since references are not secret.
            if (value is not null && value.StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase))
                throw new ExecutionException(
                    $"The password for {label} is a SECRET: reference that was not resolved. The Portal " +
                    "would store the reference text as the password; supply the value through ENV('NAME') " +
                    "or ENC:, or import with a secret provider that resolves the reference.");
            return (value, isProtected);
        }

        // ── Lookup helpers ────────────────────────────────────────────────────────

        private async Task<int> LookupUserIdAsync(string username) =>
            await TryLookupUserIdAsync(username)
            ?? throw new ExecutionException($"Portal user '{username}' not found.");

        private async Task<int?> TryLookupUserIdAsync(string username)
        {
            var resp = await GetCheckedAsync("api/admin/users");
            var users = await ReadJsonItemsAsync(resp);
            var user = users.FirstOrDefault(u =>
                u.TryGetProperty("username", out var v) &&
                v.GetString()?.Equals(username, StringComparison.OrdinalIgnoreCase) == true);
            return user.ValueKind == JsonValueKind.Undefined ? null : user.GetProperty("id").GetInt32();
        }

        private static async Task<List<JsonElement>> ReadJsonItemsAsync(HttpResponseMessage response)
        {
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var document = await JsonDocument.ParseAsync(stream);
            var root = document.RootElement;
            var items = root.ValueKind == JsonValueKind.Array
                ? root
                : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var pagedItems)
                    ? pagedItems
                    : default;

            if (items.ValueKind != JsonValueKind.Array)
                return [];

            return items.EnumerateArray().Select(item => item.Clone()).ToList();
        }

        private async Task<JsonElement?> TryLookupAlertAsync(int reportId, string name)
        {
            var response = await SendJsonAsync(HttpMethod.Get, $"api/reports/{reportId}/alerts", null);
            if (response.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var alert in response.EnumerateArray())
            {
                if (GetString(alert, "name")?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
                    return alert.Clone();
            }
            return null;
        }

        private async Task<JsonElement> LookupAlertByNameAsync(string name) =>
            await TryLookupAlertByNameAsync(name)
            ?? throw new ExecutionException($"Portal alert '{name}' not found.");

        private async Task<JsonElement?> TryLookupAlertByNameAsync(string name)
        {
            using var response = await SendGetAsync($"api/alerts/by-name/{Uri.EscapeDataString(name)}");
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return null;
            await EnsureSuccessAsync(response);
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var document = await JsonDocument.ParseAsync(stream);
            return document.RootElement.Clone();
        }

        private async Task<JsonElement?> TryLookupSubscriptionAsync(
            int reportId,
            string? name,
            string recipient)
        {
            var response = await SendJsonAsync(HttpMethod.Get, "api/subscriptions", null);
            if (response.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var subscription in response.EnumerateArray())
            {
                if (GetInt32(subscription, "reportId") != reportId)
                    continue;
                var existingName = GetString(subscription, "name");
                var nameMatches = name is null
                    ? string.IsNullOrWhiteSpace(existingName)
                      && GetString(subscription, "recipients")?.Equals(
                          recipient, StringComparison.OrdinalIgnoreCase) == true
                    : existingName?.Equals(name, StringComparison.OrdinalIgnoreCase) == true;
                if (nameMatches)
                    return subscription.Clone();
            }
            return null;
        }

        private static bool AlertMatches(JsonElement alert, CreatePortalAlertStatement stmt) =>
            GetString(alert, "visualName")?.Equals(stmt.VisualName, StringComparison.OrdinalIgnoreCase) == true
            && GetString(alert, "operator") == stmt.Operator
            && GetDecimal(alert, "threshold") == stmt.Threshold
            && StringEquals(GetString(alert, "displayName"), stmt.Metadata.DisplayName)
            && StringEquals(GetString(alert, "description"), stmt.Metadata.Description);

        private static bool SubscriptionMatches(
            JsonElement subscription,
            CreatePortalSubscriptionStatement stmt,
            string? schedule,
            Dictionary<string, string> parameters)
        {
            var existingParameters = GetStringDictionary(subscription, "parameters");
            return StringEquals(GetString(subscription, "schedule"), schedule)
                && GetBoolean(subscription, "deliverOnRefresh") == stmt.OnRefresh
                && GetString(subscription, "format")?.Equals(
                    FormatSubscription(stmt.Format), StringComparison.OrdinalIgnoreCase) == true
                && StringEquals(GetString(subscription, "smtpAlias"), stmt.SmtpAlias)
                && StringEquals(GetString(subscription, "recipients"), stmt.Recipient)
                && GetBoolean(subscription, "isActive") == stmt.IsActive
                && existingParameters.Count == parameters.Count
                && existingParameters.All(pair =>
                    parameters.TryGetValue(pair.Key, out var value) && value == pair.Value);
        }

        private static bool StringEquals(string? left, string? right) =>
            string.Equals(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase);

        private static string? GetString(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
                ? value.GetString()
                : null;

        private static int? GetInt32(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.TryGetInt32(out var result)
                ? result
                : null;

        private static decimal? GetDecimal(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.TryGetDecimal(out var result)
                ? result
                : null;

        private static bool GetBoolean(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) &&
            value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            value.GetBoolean();

        private static Dictionary<string, string> GetStringDictionary(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object)
                return new(StringComparer.OrdinalIgnoreCase);
            return value.EnumerateObject().ToDictionary(
                item => item.Name,
                item => item.Value.GetString() ?? "",
                StringComparer.OrdinalIgnoreCase);
        }

        private async Task<int> LookupGroupIdAsync(string name) =>
            await TryLookupGroupIdAsync(name)
            ?? throw new ExecutionException($"Portal group '{name}' not found.");

        private async Task<int?> TryLookupGroupIdAsync(string name)
        {
            var resp = await GetCheckedAsync("api/admin/groups");
            var groups = await resp.Content.ReadFromJsonAsync<List<JsonElement>>(_json) ?? [];
            var group = groups.FirstOrDefault(g =>
                g.TryGetProperty("name", out var v) &&
                v.GetString()?.Equals(name, StringComparison.OrdinalIgnoreCase) == true);
            return group.ValueKind == JsonValueKind.Undefined ? null : group.GetProperty("id").GetInt32();
        }

        private async Task<int> LookupFolderIdAsync(string path) =>
            await TryLookupFolderIdAsync(path)
            ?? throw new ExecutionException($"Portal folder '{path}' not found.");

        private async Task<int?> TryLookupFolderIdAsync(string path)
        {
            var resp = await GetCheckedAsync("api/folders");
            // Flatten the tree by traversing it
            var tree = await resp.Content.ReadFromJsonAsync<List<JsonElement>>(_json) ?? [];
            var match = FindFolderByPath(tree, path.TrimEnd('/'));
            return match?.GetProperty("id").GetInt32();
        }

        private static JsonElement? FindFolderByPath(IEnumerable<JsonElement> nodes, string targetPath)
        {
            foreach (var node in nodes)
            {
                if (node.TryGetProperty("path", out var p) &&
                    p.GetString()?.Equals(targetPath, StringComparison.OrdinalIgnoreCase) == true)
                    return node;
                if (node.TryGetProperty("children", out var children))
                {
                    var found = FindFolderByPath(children.EnumerateArray(), targetPath);
                    if (found.HasValue) return found;
                }
            }
            return null;
        }

        private async Task<int> LookupReportIdAsync(string name) =>
            await TryLookupReportIdAsync(name)
            ?? throw new ExecutionException($"Portal report '{name}' not found.");

        /// <summary>Resolves a report id by name or folder/name, returning null when none match.
        /// An ambiguous name still throws — that is a configuration error, not an absence.</summary>
        private async Task<int?> TryLookupReportIdAsync(string name)
        {
            var resp = await GetCheckedAsync("api/admin/reports");
            var reports = await resp.Content.ReadFromJsonAsync<List<JsonElement>>(_json) ?? [];
            var target = name.Trim();
            var matches = reports.Where(r =>
            {
                var reportName = r.TryGetProperty("name", out var n) ? n.GetString() : null;
                var folderPath = r.TryGetProperty("folderPath", out var fp)
                    ? fp.GetString()
                    : r.TryGetProperty("folder", out var f) ? f.GetString() : null;
                var combined = !string.IsNullOrWhiteSpace(folderPath) && !string.IsNullOrWhiteSpace(reportName)
                    ? (folderPath!.EndsWith('/') ? folderPath + reportName : $"{folderPath}/{reportName}")
                    : reportName;
                return reportName?.Equals(target, StringComparison.OrdinalIgnoreCase) == true
                    || combined?.Equals(target, StringComparison.OrdinalIgnoreCase) == true;
            }).ToList();
            if (matches.Count == 0)
                return null;
            if (matches.Count > 1)
                throw new ExecutionException($"Portal report name '{name}' is ambiguous. Rename one report or use a unique name.");
            return matches[0].GetProperty("id").GetInt32();
        }

        private async Task<int> LookupDatasetIdAsync(string name, string folderPath)
        {
            var resp = await GetCheckedAsync("api/datasets");
            var datasets = await resp.Content.ReadFromJsonAsync<List<JsonElement>>(_json) ?? [];
            var dataset = datasets.FirstOrDefault(d =>
                d.TryGetProperty("name", out var n) &&
                n.GetString()?.Equals(name, StringComparison.OrdinalIgnoreCase) == true &&
                d.TryGetProperty("folderPath", out var fp) &&
                fp.GetString()?.Equals(folderPath, StringComparison.OrdinalIgnoreCase) == true);
            if (dataset.ValueKind == JsonValueKind.Undefined)
                throw new ExecutionException($"Portal dataset '{name}' in folder '{folderPath}' not found.");
            return dataset.GetProperty("id").GetInt32();
        }

        // ── HTTP helpers ──────────────────────────────────────────────────────────

        private async Task CallAsync(HttpMethod method, string url, object? body, string successMessage, bool withholdAnswer = false)
        {
            HttpResponseMessage resp;
            try
            {
                using var req = new HttpRequestMessage(method, url);
                if (body is not null)
                {
                    req.Content = new StringContent(
                        JsonSerializer.Serialize(body, _json),
                        Encoding.UTF8,
                        "application/json");
                }

                await ApplyVersionHeaderAsync(req);
                resp = await MutationGuard.SendAsync(MutationGuard.IsEffectMethod(req.Method) ? EffectKind.Http : null, this,
                    () => _http.SendAsync(req), MutationGuard.HttpConclusion);
            }
            catch (HttpRequestException ex)
            {
                throw ConnectionError(ex);
            }

            if (!resp.IsSuccessStatusCode)
            {
                var bodyText = withholdAnswer
                    ? "the answer is withheld because it can repeat the protected password. Check the Portal's password rules and log."
                    : SanitizeBody(await resp.Content.ReadAsStringAsync());
                throw new ExecutionException($"Portal API error ({(int)resp.StatusCode} {resp.StatusCode}): {bodyText}");
            }

            _logger.WriteLine(successMessage, ConsoleColor.Green);
        }

        private async Task<JsonElement> SendJsonAsync(HttpMethod method, string url, object? body)
        {
            using var req = new HttpRequestMessage(method, url);
            if (body is not null)
            {
                req.Content = new StringContent(
                    JsonSerializer.Serialize(body, _json),
                    Encoding.UTF8,
                    "application/json");
            }

            HttpResponseMessage resp;
            try
            {
                await ApplyVersionHeaderAsync(req);
                resp = await MutationGuard.SendAsync(MutationGuard.IsEffectMethod(req.Method) ? EffectKind.Http : null, this,
                    () => _http.SendAsync(req), MutationGuard.HttpConclusion);
            }
            catch (HttpRequestException ex) { throw ConnectionError(ex); }
            using var _ = resp;
            var bodyText = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                throw new ExecutionException($"Portal API error ({(int)resp.StatusCode} {resp.StatusCode}): {SanitizeBody(bodyText)}");

            if (string.IsNullOrWhiteSpace(bodyText))
            {
                using var empty = JsonDocument.Parse("{}");
                return empty.RootElement.Clone();
            }

            using var doc = JsonDocument.Parse(bodyText);
            return doc.RootElement.Clone();
        }

        // ── Optimistic concurrency (portal v0.12) ─────────────────────────────────
        // Mutations on versioned portal resources require If-Match with the version from the
        // latest read (428 otherwise; 409 when stale). Scripted statements are single-writer
        // imperative commands, so the connector reads the target's current version immediately
        // before each mutation. URLs that are not versioned mutations are sent unchanged.

        private static readonly Regex[] VersionedRoutes =
        [
            new(@"^(?<r>api/admin/users/\d+)(/reset-password|/revoke-tokens)?$", RegexOptions.Compiled),
            new(@"^(?<r>api/admin/groups/\d+)(/members(/bulk-add|/bulk-remove|/\d+)?)?$", RegexOptions.Compiled),
            new(@"^(?<r>api/datasets/\d+)(/acl(/\d+)?|/move)?$", RegexOptions.Compiled),
            new(@"^(?<r>api/folders/\d+)(/acl(/\d+)?)?$", RegexOptions.Compiled),
            new(@"^(?<r>api/reports/\d+)(/script-content)?$", RegexOptions.Compiled),
            new(@"^(?<r>api/subscriptions/\d+)$", RegexOptions.Compiled)
        ];

        private async Task ApplyVersionHeaderAsync(HttpRequestMessage req)
        {
            if (req.Method == HttpMethod.Get || req.Headers.Contains("If-Match"))
                return;

            var path = (req.RequestUri?.OriginalString ?? "").Split('?')[0].TrimStart('/');
            string? resourceUrl = null;
            foreach (var route in VersionedRoutes)
            {
                var match = route.Match(path);
                if (match.Success)
                {
                    resourceUrl = match.Groups["r"].Value;
                    break;
                }
            }

            if (resourceUrl is null)
                return;

            var version = await TryReadVersionAsync(resourceUrl)
                ?? await TryReadVersionFromListAsync(resourceUrl);
            if (version is not null)
                req.Headers.TryAddWithoutValidation("If-Match", $"\"{version.Value}\"");
        }

        private async Task<long?> TryReadVersionAsync(string resourceUrl)
        {
            using var resp = await _http.GetAsync(resourceUrl);
            if (!resp.IsSuccessStatusCode)
                return null;

            var etag = resp.Headers.ETag?.Tag?.Trim('"');
            if (long.TryParse(etag, out var fromEtag) && fromEtag > 0)
                return fromEtag;

            try
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                return ReadVersionProperty(doc.RootElement);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>Fallback for resources without a single-item GET.</summary>
        private async Task<long?> TryReadVersionFromListAsync(string resourceUrl)
        {
            var lastSlash = resourceUrl.LastIndexOf('/');
            if (lastSlash <= 0 || !long.TryParse(resourceUrl[(lastSlash + 1)..], out var id))
                return null;

            using var resp = await _http.GetAsync(resourceUrl[..lastSlash]);
            if (!resp.IsSuccessStatusCode)
                return null;

            try
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return null;

                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("id", out var itemId)
                        && itemId.ValueKind == JsonValueKind.Number
                        && itemId.GetInt64() == id)
                        return ReadVersionProperty(item);
                }
            }
            catch (JsonException)
            {
                return null;
            }

            return null;
        }

        private static long? ReadVersionProperty(JsonElement element) =>
            element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("version", out var version)
                && version.ValueKind == JsonValueKind.Number
            ? version.GetInt64()
            : null;

        private async Task PublishJsonResultAsync(JsonElement json, string? intoTable, IExecutionContext context)
        {
            var table = await JsonToTableAsync(json);
            await PublishTableResultAsync(table, intoTable, context);
        }

        private static async Task PublishTableResultAsync(DataTable table, string? intoTable, IExecutionContext context)
        {
            context.LastResultSets.Clear();
            context.LastResultSets.Add(table);
            context.LastResult = table;
            context.OnResultSet?.Invoke(table);

            if (intoTable is not null)
            {
                if (!context.Connections.ContainsKey(intoTable))
                    context.Connections[intoTable] = new InMemoryDataSource();
                var destination = await context.ResolveDataSourceAsync(new TableReference(intoTable));
                await MutationGuard.WriteBatches(destination, new[] { table }.ToAsyncEnumerable());
            }
        }

        private static async Task<DataTable> JsonToTableAsync(JsonElement json)
        {
            var elements = json.ValueKind == JsonValueKind.Array
                ? json.EnumerateArray().ToList()
                : [json];

            var columns = elements
                .Where(e => e.ValueKind == JsonValueKind.Object)
                .SelectMany(e => e.EnumerateObject().Select(p => p.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (columns.Count == 0)
                columns.Add("Value");

            var table = new DataTable();
            table.SetColumns(columns);
            foreach (var element in elements)
            {
                var row = new Row(table.Schema);
                if (element.ValueKind == JsonValueKind.Object)
                {
                    foreach (var column in columns)
                    {
                        row[column] = element.TryGetProperty(column, out var value)
                            ? JsonValueToObject(value)
                            : null;
                    }
                }
                else
                {
                    row["Value"] = JsonValueToObject(element);
                }
                await table.AddRowAsync(row);
            }
            return table;
        }

        private static object? JsonValueToObject(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.TryGetInt64(out var l) ? l : value.GetDecimal(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Undefined => null,
            _ => value.GetRawText()
        };

        private async Task<int> LookupNamedChildIdAsync(string url, string name, string kind)
        {
            var json = await SendJsonAsync(HttpMethod.Get, url, null);
            var matches = json.EnumerateArray()
                .Where(e => e.TryGetProperty("name", out var n)
                    && n.GetString()?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
                .ToList();
            if (matches.Count == 0)
                throw new ExecutionException($"Portal {kind} '{name}' not found.");
            if (matches.Count > 1)
                throw new ExecutionException($"Portal {kind} '{name}' is ambiguous.");
            return matches[0].GetProperty("id").GetInt32();
        }

        private static Dictionary<string, string> BuildParameterDictionary(IReadOnlyList<SubscriptionParameter> parameters) =>
            parameters.ToDictionary(
                p => p.Name.TrimStart('@'),
                p => p.Value,
                StringComparer.OrdinalIgnoreCase);

        private static string FormatSubscription(PortalSubscriptionFormat format) => format switch
        {
            PortalSubscriptionFormat.Pdf => "PDF",
            PortalSubscriptionFormat.Csv => "CSV",
            _ => throw new ExecutionException($"Unsupported subscription format '{format}'.")
        };

        private async Task RestartPortalAsync(IExecutionContext context)
        {
            await CallAsync(HttpMethod.Post, "api/admin/service/restart", null,
                "Portal restart requested.");
        }

        private async Task ShutdownPortalAsync(IExecutionContext context)
        {
            await CallAsync(HttpMethod.Post, "api/admin/service/shutdown", null,
                "Portal shutdown requested.");
        }

        private static ExecutionException ConnectionError(HttpRequestException ex) =>
            new($"Portal connection error: {SanitizeBody(ex.Message)}");

        private async Task<HttpResponseMessage> SendGetAsync(string url)
        {
            try { return await _http.GetAsync(url); }
            catch (HttpRequestException ex) { throw ConnectionError(ex); }
        }

        /// <summary>GET that fails as an ExecutionException with a sanitized body, never a raw
        /// HttpRequestException from EnsureSuccessStatusCode.</summary>
        private async Task<HttpResponseMessage> GetCheckedAsync(string url)
        {
            var resp = await SendGetAsync(url);
            await EnsureSuccessAsync(resp);
            return resp;
        }

        private static async Task EnsureSuccessAsync(HttpResponseMessage resp)
        {
            if (resp.IsSuccessStatusCode) return;
            var status = resp.StatusCode;
            string bodyText;
            using (resp) bodyText = await resp.Content.ReadAsStringAsync();
            throw new ExecutionException($"Portal API error ({(int)status} {status}): {SanitizeBody(bodyText)}");
        }

        private static string SanitizeBody(string body)
        {
            var redacted = SecretRedactor.Redact(body) ?? string.Empty;
            return redacted.Length > 500 ? redacted[..500] + "..." : redacted;
        }

        // The Portal stores only a hash of each token, so a token is revoked by its id.
        private static string RequireReportName(string? reportName) =>
            reportName is { Length: > 0 } ? reportName : throw new ExecutionException("Revoking a share link or embed token requires FOR REPORT.");

        private async Task<(int ReportId, int Id)> LookupReportTokenIdByNameAsync(
            string tokenKind,
            string reportName,
            string name,
            string kind)
        {
            var reportId = await LookupReportIdAsync(reportName);
            var json = await SendJsonAsync(HttpMethod.Get, $"api/reports/{reportId}/{tokenKind}", null);
            var matches = json.EnumerateArray()
                .Where(e => e.TryGetProperty("name", out var n)
                    && n.GetString()?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
                .ToList();
            if (matches.Count == 0)
                throw new ExecutionException($"Portal {kind} '{name}' not found for report '{reportName}'.");
            if (matches.Count > 1)
                throw new ExecutionException($"Portal {kind} '{name}' is ambiguous for report '{reportName}'.");
            return (reportId, matches[0].GetProperty("id").GetInt32());
        }

        private static object? TryGet(JsonElement el, string prop)
        {
            if (!el.TryGetProperty(prop, out var v)) return null;
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.TryGetInt32(out int i) ? (object)i : v.GetDecimal(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => v.GetRawText()
            };
        }

        private static int MapFolderPermission(PortalFolderPermission perm) => perm switch
        {
            PortalFolderPermission.Read => 0,
            PortalFolderPermission.Execute => 1,
            PortalFolderPermission.Manage => 2,
            _ => 0
        };

        // ── Internal DTOs ─────────────────────────────────────────────────────────

        private sealed record LoginResponse(string Token, string RefreshToken, DateTime ExpiresAt);
    }
}
