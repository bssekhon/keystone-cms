<#
.SYNOPSIS
  Content serialization on this PC: pull the master database to .\serialization, push it back, or diff.

.DESCRIPTION
  Uses the same database as run-local.ps1: SQL Server LocalDB (database "Keystone") if installed,
  otherwise the file store in .\data. Pass -ConnectionString for any other SQL Server, e.g. a test environment.

  pull  master database → .\serialization (one JSON file per item, plus templates). Commit the folder.
  diff  what push would change. Changes nothing.
  push  make the master database match .\serialization. Doesn't publish: publish afterwards.

.EXAMPLE
  .\ser.ps1 pull
.EXAMPLE
  .\ser.ps1 diff -Database KeystoneTest
.EXAMPLE
  .\ser.ps1 push -ConnectionString 'Server=tcp:test-sql;Database=Keystone;User Id=deploy;Password=...;Encrypt=True'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)] [ValidateSet('pull', 'push', 'diff')] [string] $Command,
    [ValidateSet('Auto', 'SqlServer', 'File')] [string] $Store = 'Auto',
    [string] $Database = 'Keystone',
    [string] $ConnectionString,
    [string] $Module
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $Module) { $Module = Join-Path $root 'serialization\keystone.module.json' }

if ($ConnectionString) { $Store = 'SqlServer' }
if ($Store -eq 'Auto') { $Store = if (Get-Command sqllocaldb -ErrorAction SilentlyContinue) { 'SqlServer' } else { 'File' } }
if ($Store -eq 'SqlServer' -and -not $ConnectionString) {
    sqllocaldb start MSSQLLocalDB | Out-Null
    $ConnectionString = "Server=(localdb)\MSSQLLocalDB;Database=$Database;Trusted_Connection=True;TrustServerCertificate=True"
}

dotnet build (Join-Path $root 'src\Keystone.Cli') -nologo -v q | Out-Null
if ($LASTEXITCODE) { throw 'Building the CLI failed. Run: dotnet build src\Keystone.Cli' }

$cliArgs = @('ser', $Command, '--module', $Module)
$cliArgs += if ($Store -eq 'SqlServer') { @('--connection', $ConnectionString) } else { @('--store-folder', (Join-Path $root 'data')) }
dotnet run --project (Join-Path $root 'src\Keystone.Cli') --no-build -- @cliArgs
exit $LASTEXITCODE
