[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$verifyScript = Join-Path $PSScriptRoot 'verify-env.ps1'
$architectureScript = Join-Path $PSScriptRoot 'verify-architecture.ps1'
$solutionPath = Join-Path $repoRoot 'WorldEngine.sln'
$uiProjectPath = Join-Path $repoRoot 'ui\WorldEngine.UI'

$ready = & $verifyScript -NoExit
if (-not $ready) {
    Write-Error 'Environment verification failed. Resolve the FAIL items above before building.'
    exit 1
}

if (-not (Test-Path -LiteralPath $solutionPath -PathType Leaf)) {
    Write-Error 'WorldEngine.sln was not found.'
    exit 1
}

& $architectureScript
if ($LASTEXITCODE -ne 0) {
    Write-Error 'Architecture verification failed.'
    exit 1
}

if (Test-Path -LiteralPath (Join-Path $uiProjectPath 'package.json') -PathType Leaf) {
    if (-not (Test-Path -LiteralPath (Join-Path $uiProjectPath 'node_modules') -PathType Container)) {
        & npm ci --prefix $uiProjectPath
        if ($LASTEXITCODE -ne 0) {
            Write-Error 'WorldEngine UI dependency restore failed.'
            exit $LASTEXITCODE
        }
    }

    & npm run build --prefix $uiProjectPath
    if ($LASTEXITCODE -ne 0) {
        Write-Error 'WorldEngine UI build failed.'
        exit $LASTEXITCODE
    }
}

function Get-OfficialToolchainValue([string]$name) {
    $value = [Environment]::GetEnvironmentVariable($name, 'Process')
    if ([string]::IsNullOrWhiteSpace($value)) {
        $value = [Environment]::GetEnvironmentVariable($name, 'User')
    }
    return $value
}

$managedPath = Get-OfficialToolchainValue 'CSII_MANAGEDPATH'
$userDataPath = Get-OfficialToolchainValue 'CSII_USERDATAPATH'
$localModsPath = Get-OfficialToolchainValue 'CSII_LOCALMODSPATH'
$unityModProjectPath = Get-OfficialToolchainValue 'CSII_UNITYMODPROJECTPATH'
$modPostProcessorPath = Get-OfficialToolchainValue 'CSII_MODPOSTPROCESSORPATH'
$modPublisherPath = Get-OfficialToolchainValue 'CSII_MODPUBLISHERPATH'
$entitiesVersion = Get-OfficialToolchainValue 'CSII_ENTITIESVERSION'
$mscorlibPath = Get-OfficialToolchainValue 'CSII_MSCORLIBPATH'
$assemblySearchPath = Get-OfficialToolchainValue 'CSII_ASSEMBLYSEARCHPATH'

# Windows PowerShell 5.1 collapses a dynamically splatted native-command array
# into one MSBuild property. Pass each verified path as its own native argument.
& dotnet build $solutionPath --configuration $Configuration "-p:ManagedPath=$managedPath" "-p:UserDataPath=$userDataPath" "-p:LocalModsPath=$localModsPath" "-p:UnityModProjectPath=$unityModProjectPath" "-p:ModPostProcessorPath=$modPostProcessorPath" "-p:ModPublisherPath=$modPublisherPath" "-p:EntitiesVersion=$entitiesVersion" "-p:MSCORLIBPath=$mscorlibPath" "-p:AssemblySearchPathsEnv=$assemblySearchPath"
if ($LASTEXITCODE -ne 0) {
    Write-Error 'WorldEngine build failed.'
    exit $LASTEXITCODE
}

$coreTestProject = Join-Path $repoRoot 'tests\WorldEngine.Core.Tests\WorldEngine.Core.Tests.csproj'
& dotnet run --project $coreTestProject --configuration $Configuration --no-build
if ($LASTEXITCODE -ne 0) {
    Write-Error 'WorldEngine.Core tests failed.'
    exit $LASTEXITCODE
}

if ([string]::IsNullOrWhiteSpace($localModsPath)) {
    Write-Error 'CSII_LOCALMODSPATH is not configured.'
    exit 1
}
$deployPath = Join-Path $localModsPath 'WorldEngine'
$managedOutputPath = Join-Path $repoRoot ('src\WorldEngine.Mod\bin\' + $Configuration + '\net48')
$uiOutputPath = Join-Path $uiProjectPath 'dist'
$requiredArtifacts = @(
    'WorldEngine.dll',
    'WorldEngine.Core.dll',
    # Harmony for the road-cull patch (docs/adr/0002-road-cull-patch.md), from the Lib.Harmony package.
    '0Harmony.dll',
    'WorldEngine.mjs',
    'WorldEngine.css'
)

# Burst native libraries. The mod post-processor writes them only when the Mod contains
# Burst-compiled code, and the stripped Mod has none (no [BurstCompile] jobs or systems),
# so they are optional: verified like the others when produced, otherwise logged and skipped.
$burstArtifacts = @(
    'WorldEngine_win_x86_64.dll',
    'WorldEngine_linux_x86_64.so',
    'WorldEngine_mac_x86_64.bundle'
)
foreach ($artifact in $burstArtifacts) {
    if (Test-Path -LiteralPath (Join-Path $managedOutputPath $artifact) -PathType Leaf) {
        $requiredArtifacts += $artifact
    } else {
        Write-Host ('Burst artifact not produced (expected: the Mod has no Burst-compiled code): ' + $artifact)
    }
}

foreach ($artifact in $requiredArtifacts) {
    $deployedArtifact = Join-Path $deployPath $artifact
    if (-not (Test-Path -LiteralPath $deployedArtifact -PathType Leaf)) {
        Write-Error ('Deployment validation failed: missing required artifact ' + $deployedArtifact)
        exit 1
    }
    if ((Get-Item -LiteralPath $deployedArtifact).Length -le 0) {
        Write-Error ('Deployment validation failed: required artifact is empty ' + $deployedArtifact)
        exit 1
    }

    $producedRoot = if ($artifact -in @('WorldEngine.mjs', 'WorldEngine.css')) { $uiOutputPath } else { $managedOutputPath }
    $producedArtifact = Join-Path $producedRoot $artifact
    if (-not (Test-Path -LiteralPath $producedArtifact -PathType Leaf)) {
        Write-Error ('Deployment validation failed: produced artifact is missing ' + $producedArtifact)
        exit 1
    }
    $producedHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $producedArtifact).Hash
    $deployedHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $deployedArtifact).Hash
    if (-not [string]::Equals($producedHash, $deployedHash, [System.StringComparison]::OrdinalIgnoreCase)) {
        Write-Error ('Deployment validation failed: hash mismatch for ' + $artifact)
        exit 1
    }
    Write-Host ('Deployment artifact PASS: ' + $artifact + ' [' + $deployedHash + ']')
}

Write-Host ''
Write-Host ('Build succeeded: ' + $Configuration)
Write-Host ('Official local deployment: ' + $deployPath)
