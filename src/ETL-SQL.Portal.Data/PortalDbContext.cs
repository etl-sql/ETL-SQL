using ETL_SQL.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace ETL_SQL.Portal.Data;

public class PortalDbContext(DbContextOptions<PortalDbContext> options)
    : IdentityDbContext<PortalUser, PortalRole, int,
        IdentityUserClaim<int>, IdentityUserRole<int>, IdentityUserLogin<int>,
        IdentityRoleClaim<int>, IdentityUserToken<int>>(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));
    }

    public DbSet<Group> Groups => Set<Group>();
    public DbSet<SharedIdentityAuthority> SharedIdentityAuthorities => Set<SharedIdentityAuthority>();
    public DbSet<SharedTenantResource> SharedTenantResources => Set<SharedTenantResource>();
    public DbSet<SharedTenantLifecycle> SharedTenantLifecycles => Set<SharedTenantLifecycle>();
    public DbSet<SharedTenantLifecycleOperation> SharedTenantLifecycleOperations => Set<SharedTenantLifecycleOperation>();
    public DbSet<UserGroup> UserGroups => Set<UserGroup>();
    public DbSet<Folder> Folders => Set<Folder>();
    public DbSet<FolderAcl> FolderAcls => Set<FolderAcl>();
    public DbSet<Report> Reports => Set<Report>();
    public DbSet<ReportSnapshot> ReportSnapshots => Set<ReportSnapshot>();
    public DbSet<PortalExecutionJob> PortalExecutionJobs => Set<PortalExecutionJob>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<SubscriptionDelivery> SubscriptionDeliveries => Set<SubscriptionDelivery>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<AuditOutboxMessage> AuditOutboxMessages => Set<AuditOutboxMessage>();
    public DbSet<ReportJobLink> ReportJobLinks => Set<ReportJobLink>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<NativeClientAuthTransaction> NativeClientAuthTransactions => Set<NativeClientAuthTransaction>();
    public DbSet<NativeClientAuthCode> NativeClientAuthCodes => Set<NativeClientAuthCode>();
    public DbSet<NativeClientSession> NativeClientSessions => Set<NativeClientSession>();
    public DbSet<NativeClientRefreshToken> NativeClientRefreshTokens => Set<NativeClientRefreshToken>();
    public DbSet<StudioRunIdempotency> StudioRunIdempotencies => Set<StudioRunIdempotency>();
    public DbSet<ReportRefreshTrigger> ReportRefreshTriggers => Set<ReportRefreshTrigger>();
    public DbSet<Dataset> Datasets => Set<Dataset>();
    public DbSet<DatasetAcl> DatasetAcls => Set<DatasetAcl>();
    public DbSet<DatasetUserAcl> DatasetUserAcls => Set<DatasetUserAcl>();
    public DbSet<GroupStudioCapability> GroupStudioCapabilities => Set<GroupStudioCapability>();
    public DbSet<ReportFavorite> ReportFavorites => Set<ReportFavorite>();
    public DbSet<ReportAccessRequest> ReportAccessRequests => Set<ReportAccessRequest>();
    public DbSet<ReportAcl> ReportAcls => Set<ReportAcl>();
    public DbSet<ReportShareLink> ReportShareLinks => Set<ReportShareLink>();
    public DbSet<ReportEmbedToken> ReportEmbedTokens => Set<ReportEmbedToken>();
    public DbSet<SavedReportView> SavedReportViews => Set<SavedReportView>();
    public DbSet<StudioRecoveryDraft> StudioRecoveryDrafts => Set<StudioRecoveryDraft>();
    public DbSet<StudioPrivateDraft> StudioPrivateDrafts => Set<StudioPrivateDraft>();
    public DbSet<StudioPrivateDraftRevision> StudioPrivateDraftRevisions => Set<StudioPrivateDraftRevision>();
    public DbSet<ReportAlert> ReportAlerts => Set<ReportAlert>();
    public DbSet<AlertNotification> AlertNotifications => Set<AlertNotification>();
    public DbSet<ServiceAccount> ServiceAccounts => Set<ServiceAccount>();
    public DbSet<WorkloadIdentityReplay> WorkloadIdentityReplays => Set<WorkloadIdentityReplay>();
    public DbSet<PolicyVersionEntity> PolicyVersions => Set<PolicyVersionEntity>();
    public DbSet<PolicyMachineEntity> PolicyMachines => Set<PolicyMachineEntity>();
    public DbSet<GatewayEnrollmentEntity> GatewayEnrollments => Set<GatewayEnrollmentEntity>();
    public DbSet<PortalSecret> PortalSecrets => Set<PortalSecret>();
    public DbSet<PortalSharedConnection> PortalSharedConnections => Set<PortalSharedConnection>();
    public DbSet<SharedConnectionAcl> SharedConnectionAcls => Set<SharedConnectionAcl>();
    public DbSet<SharedConnectionUsage> SharedConnectionUsages => Set<SharedConnectionUsage>();
    public DbSet<GatewayAmbiguousWriteCase> GatewayAmbiguousWriteCases => Set<GatewayAmbiguousWriteCase>();
    public DbSet<GatewayAmbiguousWriteEvent> GatewayAmbiguousWriteEvents => Set<GatewayAmbiguousWriteEvent>();
    public DbSet<AdminServiceRun> AdminServiceRuns => Set<AdminServiceRun>();
    public DbSet<StewardshipSettings> StewardshipSettings => Set<StewardshipSettings>();
    public DbSet<StewardshipResolutionCategory> StewardshipResolutionCategories => Set<StewardshipResolutionCategory>();
    public DbSet<StewardshipGlossaryTerm> StewardshipGlossaryTerms => Set<StewardshipGlossaryTerm>();
    public DbSet<StewardshipAssetBadge> StewardshipAssetBadges => Set<StewardshipAssetBadge>();
    public DbSet<StewardshipAssetReview> StewardshipAssetReviews => Set<StewardshipAssetReview>();
    public DbSet<StewardshipFinding> StewardshipFindings => Set<StewardshipFinding>();
    public DbSet<StewardshipFindingDecision> StewardshipFindingDecisions => Set<StewardshipFindingDecision>();
    public DbSet<StewardshipScan> StewardshipScans => Set<StewardshipScan>();
    public DbSet<ReportScriptDraft> ReportScriptDrafts => Set<ReportScriptDraft>();
    public DbSet<ReportScriptDraftDecision> ReportScriptDraftDecisions => Set<ReportScriptDraftDecision>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // The protector is owned by this context's options (see PortalEncryptionOptions.UsePortalEncryption).
        // When absent (design-time/migrations) the converters pass values through as plaintext.
        var protector = ((IDbContextOptions)options)
            .FindExtension<PortalEncryptionOptionsExtension>()?.Protector;
        var piiConverter = new EncryptedDbConverter(protector);
        var piiNullableConverter = new EncryptedDbNullableConverter(protector);

        builder.Entity<SharedIdentityAuthority>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => x.AuthorityId).IsUnique();
            e.HasIndex(x => x.PortalHost).IsUnique();
            e.HasIndex(x => x.LoginDomain).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Issuer });
            e.Property(x => x.AuthorityId).HasMaxLength(64);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.PortalHost).HasMaxLength(253);
            e.Property(x => x.LoginDomain).HasMaxLength(253);
            e.Property(x => x.Issuer).HasMaxLength(2048);
            e.Property(x => x.ClientId).HasMaxLength(512);
            e.Property(x => x.ClientSecretReference).HasMaxLength(256);
        });

        builder.Entity<GatewayEnrollmentEntity>(e =>
        {
            e.HasKey(x => x.EnrollmentId);
            e.Property(x => x.EnrollmentId).HasMaxLength(32);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.GatewayId).HasMaxLength(128);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.WorkloadPublicKeyThumbprint).HasMaxLength(256);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.GatewayId });
            e.HasIndex(x => new { x.TenantId, x.TokenHash }).IsUnique();
        });

        builder.Entity<SharedTenantResource>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.Kind, x.LogicalId }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.ScopedId }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Kind, x.Id });
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.Kind).HasMaxLength(32);
            e.Property(x => x.LogicalId).HasMaxLength(128);
            e.Property(x => x.ScopedId).HasMaxLength(300);
        });

        builder.Entity<SharedTenantLifecycle>(e =>
        {
            e.HasKey(x => x.TenantId);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.State).HasMaxLength(32);
            e.Property(x => x.ActiveRelease).HasMaxLength(256);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => x.State);
        });

        builder.Entity<SharedTenantLifecycleOperation>(e =>
        {
            e.HasKey(x => x.OperationId);
            e.Property(x => x.OperationId).HasMaxLength(64);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.Phase).HasMaxLength(64);
            e.Property(x => x.PlatformOperator).HasMaxLength(256);
            e.Property(x => x.AuthorizationReference).HasMaxLength(256);
            e.Property(x => x.Reason).HasMaxLength(1000);
            e.Property(x => x.TargetRelease).HasMaxLength(256);
            e.Property(x => x.TargetPortalHost).HasMaxLength(253);
            e.Property(x => x.TargetLoginDomain).HasMaxLength(253);
            e.Property(x => x.TargetIssuer).HasMaxLength(2048);
            e.Property(x => x.TargetClientId).HasMaxLength(512);
            e.Property(x => x.TargetClientSecretReference).HasMaxLength(256);
            e.Property(x => x.FailureCode).HasMaxLength(128);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => new { x.Kind, x.AuthorizationReference }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Status });
        });

        builder.Entity<UserGroup>(e =>
        {
            e.HasKey(x => new { x.UserId, x.GroupId });
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.HasIndex(x => new { x.TenantId, x.UserId, x.GroupId }).IsUnique();
            e.HasOne(x => x.User).WithMany(u => u.UserGroups).HasForeignKey(x => x.UserId);
            e.HasOne(x => x.Group).WithMany(g => g.UserGroups).HasForeignKey(x => x.GroupId);
        });

        builder.Entity<FolderAcl>(e =>
        {
            e.HasOne(x => x.Folder).WithMany(f => f.Acls).HasForeignKey(x => x.FolderId);
            e.HasOne(x => x.Group).WithMany(g => g.FolderAcls).HasForeignKey(x => x.GroupId);
        });

        builder.Entity<Folder>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.HasOne(x => x.Parent).WithMany(f => f.Children).HasForeignKey(x => x.ParentId);
            e.HasMany(x => x.Reports).WithOne(r => r.Folder).HasForeignKey(r => r.FolderId);
        });

        builder.Entity<Report>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.TenantId).HasMaxLength(128);
            // Stored as text so the table reads plainly; every existing row is a report.
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20)
                .HasDefaultValue(CatalogDocumentKind.Report).HasSentinel(CatalogDocumentKind.Report);
            e.HasIndex(x => new { x.TenantId, x.FolderId });
            e.HasMany(x => x.Snapshots).WithOne(s => s.Report).HasForeignKey(s => s.ReportId);
            e.HasMany(x => x.Subscriptions).WithOne(s => s.Report).HasForeignKey(s => s.ReportId);
            e.HasMany(x => x.ReportJobLinks).WithOne(l => l.Report).HasForeignKey(l => l.ReportId);
            e.HasMany(x => x.ShareLinks).WithOne(l => l.Report).HasForeignKey(l => l.ReportId);
            e.HasMany(x => x.EmbedTokens).WithOne(t => t.Report).HasForeignKey(t => t.ReportId);
            e.HasMany(x => x.SavedViews).WithOne(v => v.Report).HasForeignKey(v => v.ReportId);
            e.HasMany(x => x.Alerts).WithOne(a => a.Report).HasForeignKey(a => a.ReportId);
        });

        builder.Entity<ReportJobLink>(e =>
        {
            e.HasIndex(x => new { x.ReportId, x.OrchestratorAlias, x.JobName }).IsUnique();
            e.HasIndex(x => x.JobName);
            e.Property(x => x.OrchestratorAlias).HasMaxLength(128);
            e.Property(x => x.JobName).HasMaxLength(256);
        });

        builder.Entity<PortalExecutionJob>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.HasIndex(x => new { x.TenantId, x.ReportId, x.Kind })
                .IsUnique()
                .HasFilter("\"kind\" = 'Refresh' AND \"status\" IN ('Pending', 'Running')");
            e.HasIndex(x => new { x.TenantId, x.CompletedAt });
        });

        builder.Entity<RefreshToken>(e =>
        {
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.UserId });
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.HasOne(x => x.User).WithMany(u => u.RefreshTokens).HasForeignKey(x => x.UserId);
        });

        builder.Entity<NativeClientAuthTransaction>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.CanonicalOrigin).HasMaxLength(512);
            e.Property(x => x.ClientId).HasMaxLength(64);
            e.Property(x => x.RedirectUri).HasMaxLength(512);
            e.Property(x => x.CodeChallenge).HasMaxLength(128);
            e.Property(x => x.CodeChallengeMethod).HasMaxLength(16);
            e.Property(x => x.ClientState).HasMaxLength(512);
            e.Property(x => x.RequestedScopes).HasMaxLength(256);
            e.Property(x => x.CsrfTokenHash).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(32);
            e.HasIndex(x => x.ExpiresAt);
            e.HasIndex(x => new { x.TenantId, x.Status });
        });

        builder.Entity<NativeClientAuthCode>(e =>
        {
            e.HasKey(x => x.CodeHash);
            e.Property(x => x.CodeHash).HasMaxLength(64);
            e.Property(x => x.TransactionId).HasMaxLength(64);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.CanonicalOrigin).HasMaxLength(512);
            e.Property(x => x.ClientId).HasMaxLength(64);
            e.Property(x => x.RedirectUri).HasMaxLength(512);
            e.Property(x => x.CodeChallenge).HasMaxLength(128);
            e.Property(x => x.CodeChallengeMethod).HasMaxLength(16);
            e.Property(x => x.Scopes).HasMaxLength(256);
            e.Property(x => x.IssuedSessionId).HasMaxLength(64);
            e.HasIndex(x => x.ExpiresAt);
            e.HasIndex(x => new { x.TenantId, x.UserId });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<NativeClientSession>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.ClientId).HasMaxLength(64);
            e.Property(x => x.Scopes).HasMaxLength(256);
            e.Property(x => x.RevokedReason).HasMaxLength(128);
            e.HasIndex(x => new { x.TenantId, x.UserId });
            e.HasIndex(x => x.ExpiresAt);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<NativeClientRefreshToken>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.SessionId).HasMaxLength(64);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.SessionId });
            e.HasIndex(x => x.ExpiresAt);
            e.HasOne(x => x.Session).WithMany(s => s.RefreshTokens).HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<StudioRunIdempotency>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.IdempotencyKey).HasMaxLength(36);
            e.Property(x => x.ScriptHash).HasMaxLength(80);
            e.Property(x => x.JobName).HasMaxLength(128);
            e.Property(x => x.State).HasMaxLength(32);
            e.Property(x => x.OwnerInstanceId).HasMaxLength(64);
            e.HasIndex(x => new { x.TenantId, x.UserId, x.PipelineId, x.IdempotencyKey }).IsUnique();
            e.HasIndex(x => x.ExpiresAt);
        });

        builder.Entity<ReportRefreshTrigger>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.CompletionId).HasMaxLength(ReportRefreshLedger.MaxCompletionIdLength);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.AttemptId).HasMaxLength(64);
            e.HasIndex(x => new { x.CompletionId, x.ReportId }).IsUnique();
        });

        builder.Entity<ServiceAccount>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ClientId).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.NormalizedName }).IsUnique();
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.Id).HasMaxLength(32);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.ClientId).HasMaxLength(35);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.NormalizedName).HasMaxLength(100);
            e.Property(x => x.Description).HasMaxLength(500);
            e.Property(x => x.SecretHash).HasMaxLength(512);
            e.Property(x => x.Scopes).HasMaxLength(256);
            e.Property(x => x.RoleNames).HasMaxLength(512);
            e.Property(x => x.SecurityStamp).HasMaxLength(32);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasOne(x => x.OwnerUser).WithMany().HasForeignKey(x => x.OwnerUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<WorkloadIdentityReplay>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.BindingId).HasMaxLength(128);
            e.Property(x => x.TokenIdHash).HasMaxLength(64);
            e.HasIndex(x => new { x.TenantId, x.BindingId, x.TokenIdHash }).IsUnique();
            e.HasIndex(x => x.ExpiresAt);
        });

        builder.Entity<PortalExecutionJob>(e =>
        {
            e.Property(x => x.ActorType).HasDefaultValue("User");
        });

        builder.Entity<ReportFavorite>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.ReportId }).IsUnique();
            e.HasOne(x => x.User).WithMany(u => u.ReportFavorites).HasForeignKey(x => x.UserId);
            e.HasOne(x => x.Report).WithMany(r => r.Favorites).HasForeignKey(x => x.ReportId);
        });

        builder.Entity<ReportAccessRequest>(e =>
        {
            e.HasIndex(x => new { x.RequesterUserId, x.ReportId })
                .IsUnique()
                .HasFilter("\"status\" = 'Pending'");
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.Reason).HasMaxLength(1000);
            e.Property(x => x.DecisionReason).HasMaxLength(1000);
            e.HasOne(x => x.Requester).WithMany().HasForeignKey(x => x.RequesterUserId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.DecidedBy).WithMany().HasForeignKey(x => x.DecidedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Report).WithMany().HasForeignKey(x => x.ReportId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ReportAcl>(e =>
        {
            e.HasIndex(x => new { x.ReportId, x.UserId })
                .IsUnique()
                .HasFilter("\"user_id\" IS NOT NULL");
            e.HasIndex(x => new { x.ReportId, x.GroupId })
                .IsUnique()
                .HasFilter("\"group_id\" IS NOT NULL");
            e.HasOne(x => x.Report).WithMany(r => r.Acls).HasForeignKey(x => x.ReportId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Group).WithMany().HasForeignKey(x => x.GroupId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ReportShareLink>(e =>
        {
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => new { x.ReportId, x.Name }).IsUnique();
            e.Property(x => x.Name).HasMaxLength(200);
            e.HasOne(x => x.Report).WithMany(r => r.ShareLinks).HasForeignKey(x => x.ReportId);
            e.HasOne(x => x.Creator).WithMany().HasForeignKey(x => x.CreatedBy);
        });

        builder.Entity<ReportEmbedToken>(e =>
        {
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => new { x.ReportId, x.Name }).IsUnique();
            e.Property(x => x.Name).HasMaxLength(200);
            e.HasOne(x => x.Report).WithMany(r => r.EmbedTokens).HasForeignKey(x => x.ReportId);
            e.HasOne(x => x.Creator).WithMany().HasForeignKey(x => x.CreatedBy);
        });

        builder.Entity<StudioRecoveryDraft>(e =>
        {
            // One draft per author per report: a newer save replaces it.
            e.HasIndex(x => new { x.UserId, x.ReportId }).IsUnique();
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Report).WithMany().HasForeignKey(x => x.ReportId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.BaseSourceRevision).HasMaxLength(200);
        });

        builder.Entity<StudioPrivateDraft>(e =>
        {
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.Name).HasMaxLength(160);
            e.Property(x => x.ContentHash).HasMaxLength(80);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Version).IsConcurrencyToken();
            // Every read is "this owner's drafts in this tenant".
            e.HasIndex(x => new { x.TenantId, x.OwnerUserId });
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<StudioPrivateDraftRevision>(e =>
        {
            e.Property(x => x.ContentHash).HasMaxLength(80);
            e.HasIndex(x => new { x.DraftId, x.Version }).IsUnique();
            e.HasOne(x => x.Draft).WithMany(d => d.Revisions).HasForeignKey(x => x.DraftId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SavedReportView>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.ReportId, x.Name }).IsUnique();
            e.HasOne(x => x.User).WithMany(u => u.SavedViews).HasForeignKey(x => x.UserId);
            e.HasOne(x => x.Report).WithMany(r => r.SavedViews).HasForeignKey(x => x.ReportId);
        });

        builder.Entity<ReportAlert>(e =>
        {
            e.HasOne(x => x.Owner).WithMany(u => u.ReportAlerts).HasForeignKey(x => x.OwnerId);
            e.HasOne(x => x.Report).WithMany(r => r.Alerts).HasForeignKey(x => x.ReportId);
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
            e.Property(x => x.DisplayName).HasMaxLength(300);
            e.Property(x => x.Description).HasMaxLength(2000);
            e.HasMany(x => x.Notifications).WithOne(n => n.Alert).HasForeignKey(n => n.AlertId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<AlertNotification>(e =>
        {
            e.HasIndex(x => new { x.AlertId, x.OrchestratorAlias, x.NotificationName }).IsUnique();
            e.Property(x => x.OrchestratorAlias).HasMaxLength(200);
            e.Property(x => x.NotificationName).HasMaxLength(200);
        });

        builder.Entity<PortalSecret>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.Name).HasMaxLength(200);
        });

        builder.Entity<PortalSharedConnection>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.Alias }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.Alias).HasMaxLength(200);
            e.Property(x => x.ConnectorType).HasMaxLength(100);
            e.Property(x => x.EnvironmentScope).HasMaxLength(100);
            e.Property(x => x.Target).HasConversion(piiNullableConverter);
            e.Property(x => x.OptionsJson).HasConversion(piiConverter);
        });

        builder.Entity<SharedConnectionAcl>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.SharedConnectionId, x.GroupId }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.HasOne(x => x.SharedConnection).WithMany(c => c.Acls).HasForeignKey(x => x.SharedConnectionId);
            e.HasOne(x => x.Group).WithMany().HasForeignKey(x => x.GroupId);
        });

        builder.Entity<SharedConnectionUsage>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.SharedConnectionId, x.ConsumerUser }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.ConsumerUser).HasMaxLength(256);
            e.HasOne(x => x.SharedConnection).WithMany().HasForeignKey(x => x.SharedConnectionId);
        });

        builder.Entity<GatewayAmbiguousWriteCase>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.OperationId }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.OperationId).HasMaxLength(128);
            e.Property(x => x.GatewayId).HasMaxLength(128);
            e.Property(x => x.ResourceId).HasMaxLength(128);
            e.Property(x => x.CorrelationId).HasMaxLength(128);
            e.Property(x => x.State).HasMaxLength(32);
            e.Property(x => x.Priority).HasMaxLength(16);
            e.Property(x => x.Owner).HasMaxLength(256);
            e.Property(x => x.Resolution).HasMaxLength(64);
        });

        builder.Entity<GatewayAmbiguousWriteEvent>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.CaseId, x.Id });
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.EventType).HasMaxLength(64);
            e.Property(x => x.Actor).HasMaxLength(256);
            e.Property(x => x.Note).HasMaxLength(4000);
            e.Property(x => x.EvidenceReference).HasMaxLength(1000);
            e.Property(x => x.Resolution).HasMaxLength(64);
            e.HasOne(x => x.Case).WithMany(x => x.Events).HasForeignKey(x => x.CaseId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AdminServiceRun>(e =>
        {
            e.HasIndex(x => new { x.ServiceName, x.StartedAtUtc });
            e.Property(x => x.ServiceName).HasMaxLength(100);
            e.Property(x => x.Outcome).HasMaxLength(20);
        });

        // ── Governance workflow state ────────────────────────────────────────────────────────
        builder.Entity<StewardshipSettings>(e =>
        {
            // Single logical row. The unique index is the constraint, not a convention someone has
            // to remember: two settings rows would mean two answers to "is this asset governed?".
            e.HasIndex(x => new { x.TenantId, x.Scope }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.Scope).HasMaxLength(64);
            e.Property(x => x.PolicyLevel).HasMaxLength(32);
        });

        builder.Entity<StewardshipResolutionCategory>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.Value }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.Value).HasMaxLength(64);
            e.Property(x => x.Label).HasMaxLength(200);
            e.Property(x => x.Color).HasMaxLength(32);
        });

        builder.Entity<StewardshipGlossaryTerm>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.Term }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.Term).HasMaxLength(200);
            e.Property(x => x.DataType).HasMaxLength(100);
            e.Property(x => x.Steward).HasMaxLength(256);
        });

        builder.Entity<StewardshipAssetBadge>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.AssetKey, x.Badge }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.AssetKey).HasMaxLength(512);
            e.Property(x => x.Badge).HasMaxLength(64);
            e.Property(x => x.AssetVersion).HasMaxLength(128);
        });

        builder.Entity<StewardshipAssetReview>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.AssetKey }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.AssetKey).HasMaxLength(512);
            e.Property(x => x.ReviewedVersion).HasMaxLength(128);
        });

        builder.Entity<StewardshipFinding>(e =>
        {
            // One live finding per asset+rule. Re-scanning updates it rather than accumulating
            // duplicates, so the queue length means "problems", not "scans".
            e.HasIndex(x => new { x.TenantId, x.AssetKey, x.RuleKey }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Status });
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.AssetKey).HasMaxLength(512);
            e.Property(x => x.RuleKey).HasMaxLength(64);
            e.Property(x => x.AssetVersion).HasMaxLength(128);
            e.Property(x => x.Status).HasMaxLength(32);
        });

        builder.Entity<StewardshipFindingDecision>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.FindingId, x.DecidedAtUtc });
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.HasOne(x => x.Finding).WithMany(f => f.Decisions).HasForeignKey(x => x.FindingId);
            e.Property(x => x.Decision).HasMaxLength(32);
            e.Property(x => x.CategoryValue).HasMaxLength(64);
            e.Property(x => x.AssetVersion).HasMaxLength(128);
            e.Property(x => x.DecidedByUserName).HasMaxLength(256);
        });

        builder.Entity<StewardshipScan>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.StartedAtUtc });
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.Trigger).HasMaxLength(32);
            e.Property(x => x.Status).HasMaxLength(32);
        });

        builder.Entity<ReportScriptDraft>(e =>
        {
            // One live draft per report. A second concurrent draft would mean two people editing
            // toward two different next versions with no way to say which one publishing meant.
            e.HasIndex(x => new { x.ReportId, x.Status });
            e.HasOne(x => x.Report).WithMany().HasForeignKey(x => x.ReportId);
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.ScriptHash).HasMaxLength(128);
            e.Property(x => x.BaseScriptHash).HasMaxLength(128);
            e.Property(x => x.AuthorUserName).HasMaxLength(256);
            e.Property(x => x.ApprovedByUserName).HasMaxLength(256);
        });

        builder.Entity<ReportScriptDraftDecision>(e =>
        {
            e.HasIndex(x => new { x.DraftId, x.DecidedAtUtc });
            e.HasOne(x => x.Draft).WithMany(d => d.Decisions).HasForeignKey(x => x.DraftId);
            e.Property(x => x.Decision).HasMaxLength(32);
            e.Property(x => x.ScriptHash).HasMaxLength(128);
            e.Property(x => x.DecidedByUserName).HasMaxLength(256);
        });

        builder.Entity<SubscriptionDelivery>(e =>
        {
            // At-most-once per recipient and scheduler completion.
            e.HasIndex(x => new { x.SubscriptionId, x.TriggerKey, x.RecipientKey }).IsUnique();
            e.HasIndex(x => x.DeliveryId);
            e.Property(x => x.Recipients).HasConversion(piiConverter);
        });

        builder.Entity<AuditOutboxMessage>(e =>
        {
            e.Property(x => x.ActorType).HasDefaultValue("User");
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.HasIndex(x => new { x.TenantId, x.EventId }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Status, x.NextAttemptAt });
            e.HasIndex(x => new { x.TenantId, x.AuditLogId });
            e.HasOne(x => x.AuditLog)
                .WithMany(x => x.OutboxMessages)
                .HasForeignKey(x => x.AuditLogId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<PolicyVersionEntity>(e =>
        {
            // A version string is unique within a tenant/environment; the active-lookup index keeps
            // retrieval and supersession bounded on the append-only table.
            e.HasIndex(x => new { x.Tenant, x.Environment, x.PolicyVersion }).IsUnique();
            e.HasIndex(x => new { x.Tenant, x.Environment, x.RolloutState });
        });

        builder.Entity<PolicyMachineEntity>(e =>
        {
            e.HasIndex(x => x.MachineId).IsUnique();
            e.HasIndex(x => new { x.Tenant, x.Environment });
        });

        builder.Entity<AuditLog>(e =>
        {
            e.Property(x => x.ActorType).HasDefaultValue("User");
            e.Property(x => x.TenantId).HasMaxLength(128);
            // Read paths that previously full-scanned this (append-heavy) table: the admin audit
            // viewer (optional action filter, newest-first, paged), usage metrics (action + time
            // window), per-report change history (resource lookup), and retention purge (time range).
            // Narrow, non-unique secondary indexes keep insert cost bounded.
            e.HasIndex(x => new { x.TenantId, x.Timestamp });
            e.HasIndex(x => new { x.TenantId, x.Action, x.Timestamp });
            e.HasIndex(x => new { x.TenantId, x.ResourceType, x.ResourceId });
        });

        builder.Entity<Group>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            // Unique across the whole deployment, not per tenant: the key is what a grant resolves
            // against, and a key that meant two different groups depending on who asked would be
            // exactly the collision it exists to remove. Filtered so rows predating the column — which
            // the migration backfills — cannot collide with each other on NULL.
            e.Property(x => x.PrincipalKey).HasMaxLength(64);
            e.HasIndex(x => x.PrincipalKey)
                .IsUnique()
                .HasFilter("\"principal_key\" IS NOT NULL");
        });

        builder.Entity<PortalUser>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            // See the Group configuration above for why this is deployment-wide unique.
            e.Property(x => x.PrincipalKey).HasMaxLength(64);
            e.HasIndex(x => x.PrincipalKey)
                .IsUnique()
                .HasFilter("\"principal_key\" IS NOT NULL");
            // ASP.NET Identity's default global username index is incompatible with a shared store.
            // Preserve its lookup index but move uniqueness to the tenant-qualified key.
            e.HasIndex(x => x.NormalizedUserName)
                .HasDatabaseName("UserNameIndex")
                .IsUnique(false);
            e.HasIndex(x => new { x.TenantId, x.NormalizedUserName })
                .IsUnique()
                .HasFilter("\"normalized_user_name\" IS NOT NULL");
            // Federated accounts are looked up by their immutable provider subject.
            e.HasIndex(x => new { x.TenantId, x.Provider, x.ExternalIssuer, x.ExternalSubject })
                .IsUnique();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.Property(x => x.ExternalIssuer).HasMaxLength(2048);
            e.Property(x => x.Email).HasConversion(piiNullableConverter);
            e.Property(x => x.NormalizedEmail).HasConversion(piiNullableConverter);
            e.Property(x => x.FirstName).HasConversion(piiNullableConverter);
            e.Property(x => x.LastName).HasConversion(piiNullableConverter);
            e.Property(x => x.PhoneNumber).HasConversion(piiNullableConverter);
        });

        builder.Entity<Subscription>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.Recipients).HasConversion(piiConverter);
        });

        builder.Entity<Folder>(e =>
        {
            e.HasIndex(x => new { x.TenantId, x.Path }).IsUnique();
        });

        builder.Entity<Dataset>(e =>
        {
            e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.TenantId).HasMaxLength(128);
            e.HasOne(x => x.OwningReport).WithMany().HasForeignKey(x => x.OwningReportId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Folder>().WithMany().HasForeignKey(x => x.FolderId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
        });

        builder.Entity<DatasetAcl>(e =>
        {
            e.HasOne(x => x.Dataset).WithMany(d => d.Acls).HasForeignKey(x => x.DatasetId);
            e.HasOne(x => x.Group).WithMany(g => g.DatasetAcls).HasForeignKey(x => x.GroupId);
        });

        builder.Entity<GroupStudioCapability>(e =>
        {
            e.HasOne(x => x.Group).WithMany(g => g.StudioCapabilities).HasForeignKey(x => x.GroupId);
            e.Property(x => x.Capability).HasMaxLength(64);
            e.HasIndex(x => new { x.GroupId, x.Capability }).IsUnique();
        });

        builder.Entity<DatasetUserAcl>(e =>
        {
            e.HasOne(x => x.Dataset).WithMany(d => d.UserAcls).HasForeignKey(x => x.DatasetId);
            // Deleting a user removes their direct grants: a grant that outlived its principal would
            // be re-attached to whoever next receives that id.
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.DatasetId, x.UserId }).IsUnique();
        });

        ApplySnakeCaseConventions(builder);
    }

    private static void ApplySnakeCaseConventions(ModelBuilder builder)
    {
        foreach (var entity in builder.Model.GetEntityTypes())
        {
            var tableName = entity.GetTableName();
            if (!string.IsNullOrEmpty(tableName))
            {
                entity.SetTableName(DatabaseNamingConvention.ToSnakeCase(tableName));
            }

            foreach (var property in entity.GetProperties())
            {
                var columnName = property.GetDefaultColumnName() ?? property.Name;
                if (!string.IsNullOrEmpty(columnName))
                {
                    property.SetColumnName(DatabaseNamingConvention.ToSnakeCase(columnName));
                }
            }

            foreach (var key in entity.GetKeys())
            {
                var keyName = key.GetName();
                if (!string.IsNullOrEmpty(keyName))
                {
                    key.SetName(DatabaseNamingConvention.ToSnakeCase(keyName));
                }
            }

            foreach (var fk in entity.GetForeignKeys())
            {
                var fkName = fk.GetConstraintName();
                if (!string.IsNullOrEmpty(fkName))
                {
                    fk.SetConstraintName(DatabaseNamingConvention.ToSnakeCase(fkName));
                }
            }

            foreach (var index in entity.GetIndexes())
            {
                var indexName = index.GetDatabaseName();
                if (!string.IsNullOrEmpty(indexName))
                {
                    index.SetDatabaseName(DatabaseNamingConvention.ToSnakeCase(indexName));
                }
            }
        }
    }
}
