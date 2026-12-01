FROM node:26-bookworm-slim@sha256:c54438ba7af5c051f986abcbd084d07111a0c442343f3c27941806a4dddcb57c AS browser-assets
WORKDIR /repo
COPY scripts/typecheck/package.json scripts/typecheck/package-lock.json scripts/typecheck/.npmrc ./scripts/typecheck/
RUN npm ci --prefix scripts/typecheck --no-audit --no-fund
COPY Directory.Build.props Directory.Build.targets Directory.Packages.props global.json NuGet.Config tsconfig.browser-build.json ./
COPY LICENSE.md NOTICE.md THIRD-PARTY-NOTICES.md THIRD-PARTY-INVENTORY.md ./
COPY scripts/ ./scripts/
COPY types/ ./types/
COPY src/ ./src/
RUN node scripts/sync-assets.js && node scripts/sync-assets.js -Check

FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /src

# Keep preparation inputs and generated outputs together for .NET freshness verification.
COPY --from=browser-assets /repo/ ./
COPY build/signing/etl-sql.snk ./build/signing/
COPY deploy/ ./deploy/
# ETL-SQL.App embeds the agent skill (etl-sql skill).
COPY tools/agent-skills/ ./tools/agent-skills/
COPY docs/ ./docs/
COPY snippets/ ./snippets/
COPY capacity-results/workloads/postgres-ha-sustained.workload.json ./capacity-results/workloads/
COPY certification-results/ha-large-job-soak-scenarios.json certification-results/ha-fault-injection-matrix.json ./certification-results/

RUN dotnet restore "src/ETL-SQL.Orchestrator.Service/ETL-SQL.Orchestrator.Service.csproj" -r linux-x64
RUN dotnet restore "src/ETL-SQL.App/ETL-SQL.App.csproj" -r linux-x64

WORKDIR "/src/src/ETL-SQL.Orchestrator.Service"
RUN dotnet build "ETL-SQL.Orchestrator.Service.csproj" -c Release -r linux-x64 --no-restore -o /app/build

FROM build AS publish
RUN dotnet publish "ETL-SQL.Orchestrator.Service.csproj" -c Release -r linux-x64 --self-contained false --no-restore -o /app/publish /p:UseAppHost=false /p:PublishSingleFile=false /p:PublishReadyToRun=false
WORKDIR "/src/src/ETL-SQL.App"
RUN dotnet publish "ETL-SQL.App.csproj" -c Release -r linux-x64 --self-contained false --no-restore -o /app/publish /p:UseAppHost=true /p:PublishSingleFile=false /p:PublishReadyToRun=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21 AS final
WORKDIR /app

# SkiaSharp (PDF chart rendering via Svg.Skia) needs fontconfig + a font at runtime
# for scheduled report/PDF exports. (The native libSkiaSharp.so itself comes from
# the SkiaSharp.NativeAssets.Linux package.)
RUN apt-get update \
    && apt-get install -y --no-install-recommends fontconfig fonts-dejavu-core libgssapi-krb5-2 \
    && rm -rf /var/lib/apt/lists/*

COPY --from=publish /app/publish .

# Create runtime data directories
RUN mkdir -p logs Snapshots Reports data Sessions

EXPOSE 5001
ENV ASPNETCORE_URLS=http://+:5001
ENV ETLSQL_SECURITY_EVENT_OUTBOX_PATH=/app/data/security-events.db
ENTRYPOINT ["dotnet", "ETL-SQL-Service.dll"]
