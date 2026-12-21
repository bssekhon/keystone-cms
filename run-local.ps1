<#
.SYNOPSIS
  Runs Keystone on this PC without Docker: CM (admin) and one or two CD nodes, each in its own window.

.DESCRIPTION
  Store:
    Auto       (default) SQL Server LocalDB if it is installed, otherwise the file store.
    SqlServer  SQL Server. Uses LocalDB unless you pass -ConnectionString (e.g. your SQL Express instance).
    File       JSON files under .\data. Needs nothing installed beyond the .NET SDK.
  Search uses the in-memory index (no Solr needed); CD reloads it after every publish.

  On the first run the store is empty, so CM seeds sample content. The admin password is
  $env:KEYSTONE_ADMIN_PASSWORD if set; otherwise a generated one is printed once in the CM window.

.EXAMPLE
  .\run-local.ps1
.EXAMPLE
  .\run-local.ps1 -Store File -CdNodes 1
.EXAMPLE
  .\run-local.ps1 -ConnectionString 'Server=.\SQLEXPRESS;Database=Keystone;Trusted_Connection=True;TrustServerCertificate=True'
#>
[CmdletBinding()]
param(
    [ValidateSet('Auto', 'SqlServer', 'File')] [string] $Store = 'Auto',
    [string] $Database = 'Keystone',
    [string] $ConnectionString,
    [ValidateRange(1, 2)] [int] $CdNodes = 2,
    [switch] $RebuildAdmin,
    [switch] $NoBrowser,
    # Stops the CM and CD apps of this checkout and closes their windows.
    [switch] $Stop
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

function Test-Tool([string] $name) { [bool](Get-Command $name -ErrorAction SilentlyContinue) }

if ($Stop) {
    $all = @(Get-CimInstance Win32_Process)
    $byId = @{}; foreach ($p in $all) { $byId[[int]$p.ProcessId] = $p }
    $apps = $all | Where-Object { $_.Name -in 'Keystone.Cm.exe', 'Keystone.Cd.exe' -and $_.ExecutablePath -like "$root\src\*" }
    $ids = @()
    foreach ($a in $apps) {
        $ids += $a.ProcessId
        # Also the "dotnet run" that started it and the window this script opened for it.
        $parent = $byId[[int]$a.ParentProcessId]
        if ($parent -and $parent.Name -eq 'dotnet.exe') {
            $ids += $parent.ProcessId
            $window = $byId[[int]$parent.ParentProcessId]
            if ($window -and $window.Name -eq 'powershell.exe' -and $window.CommandLine -like '*-NoExit -NoProfile -EncodedCommand*') { $ids += $window.ProcessId }
        }
    }
    foreach ($id in $ids) { Stop-Process -Id $id -Force -Confirm:$false -ErrorAction SilentlyContinue }
    Write-Host "Stopped $(@($apps).Count) Keystone app(s)."
    return
}

if (-not (Test-Tool dotnet)) { throw 'The .NET 10 SDK is required: https://dotnet.microsoft.com/download' }
if (-not (dotnet --list-sdks | Select-String '^10\.')) { throw 'The .NET 10 SDK is required (dotnet --list-sdks shows none).' }

foreach ($port in @(5070) + (5080..(5079 + $CdNodes))) {
    if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) {
        throw "Port $port is already in use. Close the Keystone windows from an earlier run first."
    }
}

# ---- store
if ($ConnectionString) { $Store = 'SqlServer' }
if ($Store -eq 'Auto') { $Store = if (Test-Tool sqllocaldb) { 'SqlServer' } else { 'File' } }
if ($Store -eq 'SqlServer' -and -not $ConnectionString) {
    if (-not (Test-Tool sqllocaldb)) { throw 'SQL Server LocalDB is not installed. Pass -ConnectionString, or use -Store File.' }
    sqllocaldb start MSSQLLocalDB | Out-Null
    $ConnectionString = "Server=(localdb)\MSSQLLocalDB;Database=$Database;Trusted_Connection=True;TrustServerCertificate=True"
}

# ---- build
$wwwroot = Join-Path $root 'src\Keystone.Cm\wwwroot\index.html'
if ($RebuildAdmin -or -not (Test-Path $wwwroot)) {
    if (-not (Test-Tool npm)) { throw 'Node.js (npm) is required to build the admin UI: https://nodejs.org' }
    Write-Host 'Building the admin UI...' -ForegroundColor Cyan
    Push-Location (Join-Path $root 'admin')
    try {
        if (-not (Test-Path node_modules)) { npm ci --no-audit --no-fund; if ($LASTEXITCODE) { throw 'npm ci failed.' } }
        npm run build; if ($LASTEXITCODE) { throw 'Admin build failed.' }
    } finally { Pop-Location }
}
Write-Host 'Building the .NET solution...' -ForegroundColor Cyan
dotnet build (Join-Path $root 'Keystone.sln') -nologo -v q
if ($LASTEXITCODE) { throw 'dotnet build failed.' }

# ---- start each app in its own window. Settings go to the child process only, not this shell.
function Start-KeystoneApp([string] $project, [int] $port, [string] $title) {
    $vars = [ordered]@{
        ASPNETCORE_ENVIRONMENT      = 'Development'
        DOTNET_NOLOGO               = '1'
        Keystone__Search__Provider  = 'Memory'
        Keystone__DeliveryBaseUrl   = 'http://localhost:5080'
        Keystone__Store__Provider   = $Store
        # Forms' Send email action writes .eml files here instead of sending (set Keystone__Forms__Smtp__Host to send for real).
        Keystone__Forms__Smtp__PickupDirectory = Join-Path $root 'data\mail'
    }
    if ($Store -eq 'SqlServer') { $vars['ConnectionStrings__Keystone'] = $ConnectionString }
    else { $vars['Keystone__Store__Folder'] = Join-Path $root 'data' }
    if ($env:KEYSTONE_ADMIN_PASSWORD) { $vars['Keystone__Seed__AdminPassword'] = $env:KEYSTONE_ADMIN_PASSWORD }
    if ($env:KEYSTONE_DEMO_PASSWORD) { $vars['Keystone__Seed__DemoPassword'] = $env:KEYSTONE_DEMO_PASSWORD }

    $lines = @("`$Host.UI.RawUI.WindowTitle = '$title'")
    foreach ($k in $vars.Keys) { $lines += "`$env:$k = '$($vars[$k] -replace "'", "''")'" }
    $lines += "Set-Location '$(Join-Path $root "src\$project")'"
    $lines += "dotnet run --no-build --no-launch-profile --urls http://localhost:$port"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($lines -join "`n"))
    Start-Process powershell -ArgumentList '-NoExit', '-NoProfile', '-EncodedCommand', $encoded | Out-Null
}

function Wait-Healthy([string] $url, [int] $seconds = 90) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        try { if ((Invoke-WebRequest "$url/healthz" -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200) { return $true } } catch { }
        Start-Sleep -Seconds 1
    }
    return $false
}

Write-Host "Starting CM ($Store store)..." -ForegroundColor Cyan
Start-KeystoneApp 'Keystone.Cm' 5070 'Keystone CM :5070'
# CM creates the schema and seeds on first start, so CD waits for it.
if (-not (Wait-Healthy 'http://localhost:5070')) { throw 'CM did not start within 90 seconds. Check the "Keystone CM" window.' }

$cdUrls = @()
for ($i = 0; $i -lt $CdNodes; $i++) {
    $port = 5080 + $i
    Start-KeystoneApp 'Keystone.Cd' $port "Keystone CD :$port"
    $cdUrls += "http://localhost:$port"
}
foreach ($u in $cdUrls) { if (-not (Wait-Healthy $u)) { throw "CD at $u did not start. Check its window." } }

Write-Host ''
Write-Host 'Keystone is running.' -ForegroundColor Green
Write-Host "  Admin (CM): http://localhost:5070   user: admin"
Write-Host "  Site (CD):  $($cdUrls -join ', ')"
Write-Host "  Store:      $(if ($Store -eq 'SqlServer') { $ConnectionString } else { Join-Path $root 'data' })"
Write-Host '  First run without KEYSTONE_ADMIN_PASSWORD: the admin password is in the CM window.'
Write-Host '  Stop: .\run-local.ps1 -Stop  (or close the Keystone windows)'
if (-not $NoBrowser) { Start-Process 'http://localhost:5070' }
