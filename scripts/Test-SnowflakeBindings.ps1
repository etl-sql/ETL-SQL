# Linux amd64 Docker. The upstream latest image still contains 0.0.9.
$ErrorActionPreference = 'Stop'
$previous = $env:ETLSQL_SNOWFLAKE_BINDINGS
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $context = New-Item -ItemType Directory -Force -Path 'TestResults/snowflake-0.0.10'
    $archive = 'snowflake-emulator_0.0.10_Linux_x86_64.tar.gz'
    $package = Join-Path $context.FullName $archive
    if (!(Test-Path -LiteralPath $package)) {
        gh release download v0.0.10 -R nnnkkk7/snowflake-emulator -p $archive -D $context.FullName
        if ($LASTEXITCODE) { throw 'Snowflake emulator download failed' }
    }
    if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne
        '1940aeb1d5537103f55cbf0ea72c30784dc55167407c65df667fe4a19eb67b75') {
        throw 'Snowflake emulator checksum mismatch'
    }

    tar -xf $package -C $context.FullName snowflake-emulator LICENSE
    if ($LASTEXITCODE) { throw 'Snowflake emulator extraction failed' }
    docker build --platform linux/amd64 -f scripts/SnowflakeBindings.Dockerfile -t local/etl-snowflake:0.0.10 $context.FullName
    if ($LASTEXITCODE) { throw 'Snowflake emulator build failed' }

    $env:ETLSQL_SNOWFLAKE_BINDINGS = '1'
    dotnet test tests/ETL-SQL.Tests --filter 'FullyQualifiedName~SnowflakeEmulatorIntegrationTests|FullyQualifiedName~WarehouseMarkerContractTests'
    if ($LASTEXITCODE) { throw 'Snowflake binding tests failed' }
}
finally {
    $env:ETLSQL_SNOWFLAKE_BINDINGS = $previous
    Pop-Location
}
