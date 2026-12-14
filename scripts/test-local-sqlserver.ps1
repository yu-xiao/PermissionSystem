#Requires -Version 7.0
[CmdletBinding()]
param(
    [switch] $AllIntegrationTests,
    [string] $Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$backend = Join-Path (Split-Path -Parent $PSScriptRoot) 'backend'
$settingsPath = Join-Path $backend 'PermissionSystem.Api/appsettings.Development.local.json'
$testDatabase = 'PermissionSystem_IntegrationTests'
try {
    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json -AsHashtable
    $builder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($settings.ConnectionStrings.DefaultConnection)
} catch {
    throw 'Cannot read the local API database configuration.'
}

$server = ($builder.get_DataSource() -split '[\\,]')[0]
if ($server -notin @('.', '(local)', 'localhost', '127.0.0.1', [Environment]::MachineName) -or
    $builder.get_AttachDBFilename() -or $builder.get_FailoverPartner() -or
    $builder.get_InitialCatalog() -cne 'PermissionSystemDb') {
    throw 'Expected the local PermissionSystemDb development configuration.'
}
$builder.set_InitialCatalog($testDatabase)
$connectionString = $builder.get_ConnectionString()
$connection = [System.Data.SqlClient.SqlConnection]::new($connectionString)
try {
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = "SELECT DB_NAME() WHERE SERVERPROPERTY('MachineName') = @machine"
    [void] $command.Parameters.AddWithValue('@machine', [Environment]::MachineName)
    if ($command.ExecuteScalar() -cne $testDatabase) {
        throw 'Unexpected SQL Server or database.'
    }
    # The OAuth host runs MigrateAsync at startup. Require a reviewed, up-to-date schema first.
    $command.CommandText = 'SELECT MigrationId FROM dbo.__EFMigrationsHistory ORDER BY MigrationId'
    $reader = $command.ExecuteReader()
    $applied = @(while ($reader.Read()) { $reader.GetString(0) })
} catch {
    throw 'Cannot verify the local PermissionSystem_IntegrationTests database and migration history.'
} finally {
    if ($command) { $command.Dispose() }
    $connection.Dispose()
}
$expected = @(Get-ChildItem (Join-Path $backend 'PermissionSystem.Infrastructure/Data/Migrations') -Filter '*.cs' |
    Where-Object { $_.Name -match '^\d+_' -and $_.Name -notlike '*.Designer.cs' } | Select-Object -ExpandProperty BaseName)
if (!$expected.Count -or (Compare-Object $expected $applied -CaseSensitive)) {
    throw 'Review and apply the pending migrations to the isolated test database first.'
}

$start = [System.Diagnostics.ProcessStartInfo]::new((Get-Command dotnet -CommandType Application | Select-Object -First 1).Source)
$start.UseShellExecute = $false
$start.WorkingDirectory = $backend
$start.Environment['PERMISSION_SYSTEM_SQLSERVER_TEST_CONNECTION'] = $connectionString
foreach ($id in '006', '008', '010', '011', '012') {
    $start.Environment["PERMISSION_SYSTEM_AIC${id}_SQL_TEST_CONNECTION"] = $connectionString
    if ($id -in '010', '011', '012') {
        $start.Environment["PERMISSION_SYSTEM_AIC${id}_SQL_TEST_ISOLATED"] = '1'
    }
}
$arguments = @('test', 'PermissionSystem.IntegrationTests', '-c', $Configuration, '--no-restore')
if (!$AllIntegrationTests) { $arguments += @('--filter', 'Category=SqlServer') }
# Use the SDK host for the temporary signing keys on Windows.
$arguments += @('--', "RunConfiguration.DotNetHostPath=$($start.FileName)")
foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
$process = [System.Diagnostics.Process]::Start($start)
try {
    $process.WaitForExit()
    exit $process.ExitCode
} finally {
    $process.Dispose()
}
