FROM node:26-bookworm-slim@sha256:91800df00693b328158b9ed5ed77eb28d63afdba500fed37789eed57dc17e214 AS browser-assets
WORKDIR /repo
COPY scripts/typecheck/package.json scripts/typecheck/package-lock.json scripts/typecheck/.npmrc ./scripts/typecheck/
RUN npm ci --prefix scripts/typecheck --no-audit --no-fund
# The same inputs as the shipped images: preparation fingerprints every one of them, and the .NET
# stage rejects a manifest computed from a different set.
COPY Directory.Build.props Directory.Build.targets Directory.Packages.props global.json NuGet.Config tsconfig.browser-build.json ./
COPY LICENSE.md NOTICE.md THIRD-PARTY-NOTICES.md THIRD-PARTY-INVENTORY.md ./
COPY scripts/ ./scripts/
COPY types/ ./types/
COPY src/ ./src/
RUN node scripts/sync-assets.js && node scripts/sync-assets.js -Check

FROM mcr.microsoft.com/dotnet/sdk:11.0@sha256:d50f6bd1a60bcc7a16eb0ea542e5663a7ddba5308a35f106c53e5c4465873831 AS publish
WORKDIR /src

# Keep preparation inputs and generated outputs together for .NET freshness verification.
COPY --from=browser-assets /repo/ ./
COPY ["build/signing/etl-sql.snk", "build/signing/"]
COPY ["tools/lean-worker-experiment/", "tools/lean-worker-experiment/"]
COPY ["docs/", "docs/"]
COPY ["snippets/", "snippets/"]

RUN dotnet publish "tools/lean-worker-experiment/ETL-SQL.Worker.csproj" -c Release -r linux-x64 \
    --self-contained false -o /app/publish \
    /p:UseAppHost=true /p:PublishSingleFile=false /p:PublishReadyToRun=false \
    /p:NuGetAudit=false /p:TreatWarningsAsErrors=false

FROM mcr.microsoft.com/dotnet/runtime:11.0@sha256:1799541dc189be2b0f17890bfa9900572769342657518de4d0fc2ceba36e76c1 AS final
WORKDIR /app
RUN apt-get update \
    && apt-get install -y --no-install-recommends fontconfig fonts-dejavu-core libgssapi-krb5-2 \
    && rm -rf /var/lib/apt/lists/*
COPY --from=publish /app/publish .
ENV ETLSQL_SECURITY_EVENT_OUTBOX_PATH=/tmp/security-events.db
ENV Logging__AppLog__Directory=/tmp/logs
USER 65532:65532
ENTRYPOINT ["/app/etl-sql-worker"]
