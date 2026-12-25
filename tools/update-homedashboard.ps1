param(
    [string]$Repository = "TrapEmAll/HomeDashboard",
    [string]$Branch = "main",
    [string]$Tag = "",
    [string]$Port = "5000",
    [string]$ApiServiceName = "HomeDashboard.Api",
    [string]$AgentServiceName = "HomeDashboard.Agent",
    [switch]$SelfContained,
    [switch]$NoStart
)

$ErrorActionPreference = "Stop"

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Run this script from an elevated PowerShell window."
    }
}

function Stop-ExistingService {
    param([string]$Name)

    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -ne $service -and $service.Status -ne "Stopped") {
        Write-Host "Stopping $Name..."
        Stop-Service -Name $Name -Force
        $service.WaitForStatus("Stopped", "00:00:30")
    }
}

function Start-ExistingService {
    param([string]$Name)

    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -ne $service -and $service.Status -ne "Running") {
        Write-Host "Starting $Name..."
        Start-Service -Name $Name
    }
}

function Save-IfExists {
    param(
        [string]$Path,
        [string]$Destination
    )

    Copy-PathExact $Path $Destination
}

function Restore-IfExists {
    param(
        [string]$Path,
        [string]$Destination
    )

    Copy-PathExact $Path $Destination
}

function Copy-PathExact {
    param(
        [string]$Path,
        [string]$Destination
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }

    $item = Get-Item -LiteralPath $Path
    if (-not $item.PSIsContainer) {
        New-Item -ItemType Directory -Path (Split-Path $Destination) -Force | Out-Null
        Copy-Item -LiteralPath $item.FullName -Destination $Destination -Force
        return
    }

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $sourcePath = $item.FullName.TrimEnd('\')
    $sourcePrefixLength = $sourcePath.Length + 1
    Get-ChildItem -LiteralPath $sourcePath -Recurse -File | ForEach-Object {
        $relativePath = $_.FullName.Substring($sourcePrefixLength)
        $destinationFile = Join-Path $Destination $relativePath
        New-Item -ItemType Directory -Path (Split-Path $destinationFile) -Force | Out-Null
        Copy-Item -LiteralPath $_.FullName -Destination $destinationFile -Force
    }
}

function Save-UserState {
    param(
        [string]$SourceRoot,
        [string]$ApiOutput,
        [string]$AgentOutput,
        [string]$BackupRoot
    )

    Save-IfExists (Join-Path $ApiOutput "appsettings.Local.json") (Join-Path $BackupRoot "package/api/appsettings.Local.json")
    Save-IfExists (Join-Path $ApiOutput "data") (Join-Path $BackupRoot "package/api/data")
    Save-IfExists (Join-Path $AgentOutput "appsettings.Local.json") (Join-Path $BackupRoot "package/agent/appsettings.Local.json")
    Save-IfExists (Join-Path $SourceRoot "src/HomeDashboard.Api/appsettings.Local.json") (Join-Path $BackupRoot "source/api/appsettings.Local.json")
    Save-IfExists (Join-Path $SourceRoot "src/HomeDashboard.Api/data") (Join-Path $BackupRoot "source/api/data")
    Save-IfExists (Join-Path $SourceRoot "src/HomeDashboard.Agent/appsettings.Local.json") (Join-Path $BackupRoot "source/agent/appsettings.Local.json")
}

function Restore-UserState {
    param(
        [string]$SourceRoot,
        [string]$ApiOutput,
        [string]$AgentOutput,
        [string]$BackupRoot
    )

    Restore-IfExists (Join-Path $BackupRoot "package/api/appsettings.Local.json") (Join-Path $ApiOutput "appsettings.Local.json")
    Restore-IfExists (Join-Path $BackupRoot "package/api/data") (Join-Path $ApiOutput "data")
    Restore-IfExists (Join-Path $BackupRoot "package/agent/appsettings.Local.json") (Join-Path $AgentOutput "appsettings.Local.json")
    Restore-IfExists (Join-Path $BackupRoot "source/api/appsettings.Local.json") (Join-Path $SourceRoot "src/HomeDashboard.Api/appsettings.Local.json")
    Restore-IfExists (Join-Path $BackupRoot "source/api/data") (Join-Path $SourceRoot "src/HomeDashboard.Api/data")
    Restore-IfExists (Join-Path $BackupRoot "source/agent/appsettings.Local.json") (Join-Path $SourceRoot "src/HomeDashboard.Agent/appsettings.Local.json")
}

function Sync-SourceTree {
    param(
        [string]$Source,
        [string]$Destination
    )

    $sourcePath = (Resolve-Path $Source).Path.TrimEnd('\')
    $destinationPath = (Resolve-Path $Destination).Path.TrimEnd('\')
    $sourcePrefixLength = $sourcePath.Length + 1
    $copied = 0

    Get-ChildItem -LiteralPath $sourcePath -Recurse -File | ForEach-Object {
        $relativePath = $_.FullName.Substring($sourcePrefixLength)
        $destinationFile = Join-Path $destinationPath $relativePath
        $destinationDirectory = Split-Path $destinationFile
        New-Item -ItemType Directory -Path $destinationDirectory -Force | Out-Null
        Copy-Item -LiteralPath $_.FullName -Destination $destinationFile -Force
        $copied++
    }

    if ($copied -eq 0) {
        throw "Downloaded archive did not contain any source files."
    }

    Write-Host "Synchronized $copied source files."
}

function Assert-SourceConsistency {
    param([string]$Root)

    $operationsService = Join-Path $Root "src/HomeDashboard.Api/OperationsService.cs"
    $contracts = Join-Path $Root "src/HomeDashboard.Contracts/DashboardContracts.cs"
    if ((Test-Path $operationsService) -and
        (-not (Test-Path $contracts) -or -not (Select-String -LiteralPath $contracts -SimpleMatch "record OperationsSnapshot" -Quiet))) {
        throw "The downloaded source archive is inconsistent: operations API contracts are missing. Download main again and retry."
    }
}

function Remove-ScheduledUpdateTask {
    # Native commands write to stderr even on benign "task not found"; under
    # $ErrorActionPreference = "Stop" PowerShell turns that into a terminating error
    # that $ErrorActionPreference reset alone does not cover. Use cmd redirection so
    # PowerShell never sees the error record.
    $exists = cmd /c "schtasks /Query /TN HomeDashboard-Update >nul 2>&1 && echo Y"
    if ("Y" -eq $exists) {
        cmd /c "schtasks /Delete /TN HomeDashboard-Update /F >nul 2>&1"
    }
}

Assert-Administrator

# Package mode: the installed package tools directory has no publish script or source
# tree, so it updates by swapping in a packaged release zip instead of rebuilding.
$sourceRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$publishScript = Join-Path $sourceRoot "tools/publish-windows.ps1"
$packageMode = -not (Test-Path $publishScript)

# An installed package is rooted at the directory holding tools\ (this script's parent);
# a source checkout roots everything under outputs\HomeDashboard-Windows instead.
$packageRoot = if ($packageMode) { $sourceRoot } else { Join-Path $sourceRoot "outputs/HomeDashboard-Windows" }
$installScript = Join-Path $packageRoot "tools/install-homedashboard.ps1"
$apiOutput = Join-Path $packageRoot "api"
$agentOutput = Join-Path $packageRoot "agent"
$packageZipName = "HomeDashboard-Windows.zip"
if ($packageMode) {
    $zipUrl = if ($Tag) { "https://github.com/$Repository/releases/download/$Tag/$packageZipName" }
    else { "https://github.com/$Repository/releases/latest/download/$packageZipName" }
}
elseif ($Tag) {
    $zipUrl = "https://github.com/$Repository/archive/refs/tags/$Tag.zip"
}
else {
    $zipUrl = "https://github.com/$Repository/archive/refs/heads/$Branch.zip"
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) "HomeDashboard-update-$([Guid]::NewGuid().ToString('n'))"
$downloadZip = Join-Path $tempRoot "source.zip"
$extractRoot = Join-Path $tempRoot "extract"
$previousPackageRoot = Join-Path $tempRoot "previous-package"
$backupRoot = Join-Path $sourceRoot "backups/HomeDashboard-update-$(Get-Date -Format 'yyyyMMdd-HHmmss')"

New-Item -ItemType Directory -Path $tempRoot, $extractRoot, $backupRoot -Force | Out-Null
Set-Content -LiteralPath (Join-Path $backupRoot "BACKUP-INFO.txt") -Value @(
    "HomeDashboard user-state backup"
    "Created: $(Get-Date -Format 'o')"
    "Source: $Repository/$Branch"
    "Restore by copying backup/api and backup/agent into the package root."
)

try {
    # Download and validate before touching the running services: a bad URL or a
    # corrupt archive must never take the dashboard down.
    Write-Host "Downloading $zipUrl..."
    New-Item -ItemType Directory -Path $tempRoot, $extractRoot -Force | Out-Null
    Invoke-WebRequest -Uri $zipUrl -OutFile $downloadZip
    Expand-Archive -Path $downloadZip -DestinationPath $extractRoot -Force

    # The release package is zipped from the package root (api/, agent/, tools/ at
    # archive root); source archives carry a single top-level directory instead.
    $topLevel = @(Get-ChildItem -Path $extractRoot | Where-Object { $_.PSIsContainer })
    if ($topLevel.Count -eq 1 -and $topLevel[0].Name -like "HomeDashboard-*") {
        $downloadedRoot = $topLevel[0]
    }
    elseif ($packageMode -and (Test-Path (Join-Path $extractRoot "api"))) {
        $downloadedRoot = Get-Item -LiteralPath $extractRoot
    }
    elseif ($topLevel.Count -gt 0) {
        $downloadedRoot = $topLevel[0]
    }
    else {
        throw "Downloaded archive did not contain a usable folder."
    }

    if ($packageMode) {
        $packagedApi = Join-Path $downloadedRoot.FullName "api"
        $packagedAgent = Join-Path $downloadedRoot.FullName "agent"
        if (-not (Test-Path (Join-Path $packagedApi "HomeDashboard.Api.exe")) -or
            -not (Test-Path (Join-Path $packagedAgent "HomeDashboard.Agent.exe"))) {
            throw "The downloaded release package did not contain the API and agent executables."
        }
    }

    Write-Host "Saving user configuration and data to $backupRoot..."
    Save-UserState $sourceRoot $apiOutput $agentOutput $backupRoot
    Save-IfExists $packageRoot $previousPackageRoot

    Stop-ExistingService $ApiServiceName
    Stop-ExistingService $AgentServiceName

    if ($packageMode) {
        $packagedApi = Join-Path $downloadedRoot.FullName "api"
        $packagedAgent = Join-Path $downloadedRoot.FullName "agent"

        Write-Host "Installing the downloaded release package..."
        Sync-SourceTree $packagedApi $apiOutput
        Sync-SourceTree $packagedAgent $agentOutput
        Sync-SourceTree (Join-Path $downloadedRoot.FullName "tools") (Join-Path $packageRoot "tools")
        Restore-UserState $sourceRoot $apiOutput $agentOutput $backupRoot
    }
    else {
        Assert-SourceConsistency $downloadedRoot.FullName
        Write-Host "Updating source files..."
        Sync-SourceTree $downloadedRoot.FullName $sourceRoot
        Assert-SourceConsistency $sourceRoot
    }

    Write-Host "Recording source revision..."
    try {
        if ($Tag) {
            $buildInfo = [pscustomobject]@{
                repository = $Repository
                branch = $Tag
                revision = $Tag
                builtAtUtc = (Get-Date).ToUniversalTime().ToString("o")
            }
        }
        else {
            $headCommit = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/commits/$Branch" -Headers @{ "User-Agent" = "HomeDashboard-Updater" }
            $buildInfo = [pscustomobject]@{
                repository = $Repository
                branch = $Branch
                revision = [string]$headCommit.sha
                builtAtUtc = [DateTimeOffset]::Parse([string]$headCommit.commit.committer.date).UtcDateTime.ToString("o")
            }
        }
    }
    catch {
        Write-Warning "The source revision could not be read from GitHub; marking this build as unknown."
        $buildInfo = [pscustomobject]@{ repository = $Repository; branch = $Branch; revision = "unknown"; builtAtUtc = (Get-Date).ToUniversalTime().ToString("o") }
    }
    if ($packageMode) {
        # The release zip carries build-info.json stamped by CI; nothing to rebuild here.
        Write-Host "Package updated from $zipUrl."
    }
    else {
        Set-Content -LiteralPath (Join-Path $sourceRoot "build-info.json") -Value ($buildInfo | ConvertTo-Json -Compress) -Encoding UTF8

        Write-Host "Publishing Windows package..."
        & $publishScript -SelfContained:$SelfContained

        Restore-UserState $sourceRoot $apiOutput $agentOutput $backupRoot

        if (-not (Test-Path $installScript)) {
            throw "Packaged installer was not created at '$installScript'."
        }

        Write-Host "Reinstalling Windows services..."
        & $installScript -Port $Port -SkipPublish
    }

    if (-not $NoStart) {
        Start-ExistingService $ApiServiceName
        Start-ExistingService $AgentServiceName
    }

    Write-Host "HomeDashboard updated from $Repository/$Branch."
    Write-Host "User-state backup retained at $backupRoot."
}
catch {
    $updateError = $_
    Write-Warning "Update failed. Restoring the previous package and user state."
    try {
        Restore-IfExists $previousPackageRoot $packageRoot
        Restore-UserState $sourceRoot $apiOutput $agentOutput $backupRoot
        if (-not $NoStart) {
            Start-ExistingService $ApiServiceName
            Start-ExistingService $AgentServiceName
        }
        Write-Warning "Rollback completed. The durable user-state backup remains at '$backupRoot'."
    }
    catch {
        Write-Warning "Automatic rollback encountered an error: $($_.Exception.Message)"
        Write-Warning "The durable user-state backup remains at '$backupRoot'."
    }
    throw $updateError
}
finally {
    Remove-Item $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    Remove-ScheduledUpdateTask
}
