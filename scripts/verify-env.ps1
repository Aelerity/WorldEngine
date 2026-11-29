[CmdletBinding()]
param(
    [switch]$NoExit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$checks = New-Object System.Collections.Generic.List[object]
$requiredFailure = $false

function Add-Check {
    param(
        [string]$Name,
        [ValidateSet('PASS', 'WARN', 'FAIL')]
        [string]$Status,
        [string]$Detail,
        [bool]$Required = $true
    )

    $script:checks.Add([pscustomobject]@{
        Name = $Name
        Status = $Status
        Detail = $Detail
        Required = $Required
    })

    if ($Required -and $Status -eq 'FAIL') {
        $script:requiredFailure = $true
    }
}

function Get-ScopedEnvironmentValue {
    param([string]$Name)

    foreach ($scope in @('Process', 'User', 'Machine')) {
        $value = [Environment]::GetEnvironmentVariable($Name, $scope)
        if (-not [string]::IsNullOrWhiteSpace($value)) {
            return [pscustomobject]@{ Value = $value; Scope = $scope }
        }
    }

    return $null
}

function Get-PathSetUnityVersionReadiness {
    param([AllowNull()][string]$UserUnityVersion)

    # The installed ModPostProcessor.PathSet reads this variable from User scope,
    # even when build.ps1 and MSBuild have a usable Process-scope value.
    if ([string]::IsNullOrWhiteSpace($UserUnityVersion)) {
        return [pscustomobject]@{
            Ready = $false
            Detail = 'CSII_UNITYVERSION is absent from User scope; the installed ModPostProcessor.PathSet will reject it'
        }
    }

    $key = 'HKEY_LOCAL_MACHINE\SOFTWARE\Unity Technologies\Installer\Unity ' + $UserUnityVersion
    $fallback = Join-Path 'C:\Program Files\Unity\Hub\Editor' $UserUnityVersion
    try {
        $location = [Microsoft.Win32.Registry]::GetValue($key, 'Location x64', $fallback)
        $editor = Join-Path ([string]$location) 'Editor'
        $null = Get-ChildItem -LiteralPath $editor -Force -ErrorAction Stop | Select-Object -First 1
    }
    catch {
        return [pscustomobject]@{
            Ready = $false
            Detail = 'PathSet Unity editor path is absent or unreadable for User-scope CSII_UNITYVERSION ' + $UserUnityVersion
        }
    }

    return [pscustomobject]@{
        Ready = $true
        Detail = 'User-scope CSII_UNITYVERSION ' + $UserUnityVersion + '; Unity editor path readable: ' + $editor
    }
}

function Find-CS2ThroughSteam {
    $steamRoots = New-Object System.Collections.Generic.List[string]
    $registryLocations = @(
        'HKCU:\Software\Valve\Steam',
        'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam'
    )

    foreach ($location in $registryLocations) {
        $steam = Get-ItemProperty -LiteralPath $location -ErrorAction SilentlyContinue
        if ($null -ne $steam) {
            foreach ($propertyName in @('SteamPath', 'InstallPath')) {
                $property = $steam.PSObject.Properties[$propertyName]
                if ($null -ne $property -and -not [string]::IsNullOrWhiteSpace([string]$property.Value)) {
                    $steamRoots.Add([string]$property.Value)
                }
            }
        }
    }

    $programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
    if (-not [string]::IsNullOrWhiteSpace($programFilesX86)) {
        $steamRoots.Add((Join-Path $programFilesX86 'Steam'))
    }

    $libraries = New-Object System.Collections.Generic.List[string]
    foreach ($steamRoot in ($steamRoots | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $steamRoot -PathType Container)) {
            continue
        }

        $libraries.Add($steamRoot)
        $libraryFile = Join-Path $steamRoot 'steamapps\libraryfolders.vdf'
        if (Test-Path -LiteralPath $libraryFile -PathType Leaf) {
            foreach ($line in Get-Content -LiteralPath $libraryFile) {
                if ($line -match '^\s*\x22path\x22\s+\x22([^\x22]+)\x22') {
                    $libraries.Add($matches[1].Replace('\\', '\'))
                }
            }
        }
    }

    foreach ($library in ($libraries | Select-Object -Unique)) {
        $manifest = Join-Path $library 'steamapps\appmanifest_949230.acf'
        if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) {
            continue
        }

        $manifestText = Get-Content -LiteralPath $manifest -Raw
        if ($manifestText -match '\x22installdir\x22\s+\x22([^\x22]+)\x22') {
            $candidate = Join-Path $library ('steamapps\common\' + $matches[1])
            if (Test-Path -LiteralPath (Join-Path $candidate 'Cities2.exe') -PathType Leaf) {
                return [pscustomobject]@{ Path = $candidate; Manifest = $manifest }
            }
        }
    }

    return $null
}

try {
    $os = Get-CimInstance Win32_OperatingSystem
    $osDetail = '{0} {1} (build {2}), {3}' -f $os.Caption.Trim(), $os.Version, $os.BuildNumber, $env:PROCESSOR_ARCHITECTURE
    Add-Check 'Windows' 'PASS' $osDetail
} catch {
    Add-Check 'Windows' 'WARN' ('Unable to query full OS details: ' + $_.Exception.Message) $false
}

Add-Check 'PowerShell' 'PASS' ($PSVersionTable.PSVersion.ToString())

$gitCommand = Get-Command git -ErrorAction SilentlyContinue
if ($null -eq $gitCommand) {
    Add-Check 'Git' 'FAIL' 'Not found'
} else {
    $gitVersion = (& $gitCommand.Source --version 2>$null | Select-Object -First 1)
    Add-Check 'Git' 'PASS' ([string]$gitVersion)
}

$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
$usableSdkLines = @()
if ($null -eq $dotnetCommand) {
    Add-Check '.NET SDK' 'FAIL' 'dotnet was not found; install a supported .NET SDK (8.0 or newer)'
    Add-Check '.NET runtimes' 'WARN' 'dotnet was not found' $false
} else {
    $sdkLines = @(& $dotnetCommand.Source --list-sdks 2>$null)
    foreach ($line in $sdkLines) {
        if ($line -match '^([0-9]+)\.') {
            if ([int]$matches[1] -ge 8) {
                $usableSdkLines += $line
            }
        }
    }

    if ($usableSdkLines.Count -eq 0) {
        Add-Check '.NET SDK' 'FAIL' 'No .NET SDK 8.0 or newer is installed (runtimes alone are insufficient)'
    } else {
        Add-Check '.NET SDK' 'PASS' (($usableSdkLines | ForEach-Object { ($_ -split '\s+')[0] }) -join ', ')
    }

    $runtimeLines = @(& $dotnetCommand.Source --list-runtimes 2>$null)
    if ($runtimeLines.Count -gt 0) {
        Add-Check '.NET runtimes' 'PASS' (($runtimeLines | ForEach-Object { ($_ -split '\s+\[')[0] }) -join '; ') $false
    } else {
        Add-Check '.NET runtimes' 'WARN' 'No runtimes reported' $false
    }
}

$frameworkReference = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\mscorlib.dll'
if (Test-Path -LiteralPath $frameworkReference -PathType Leaf) {
    Add-Check '.NET Framework 4.8 refs' 'PASS' 'Developer/targeting pack found'
} else {
    Add-Check '.NET Framework 4.8 refs' 'FAIL' 'Runtime is installed, but the v4.8 developer/targeting pack reference assemblies are missing'
}

$uiProjectPresent = Test-Path -LiteralPath (Join-Path $repoRoot 'ui\WorldEngine.UI\package.json') -PathType Leaf
$nodeCommand = Get-Command node -ErrorAction SilentlyContinue
if ($null -eq $nodeCommand) {
    if ($uiProjectPresent) {
        Add-Check 'Node.js' 'FAIL' 'Not found; the Phase 0 UI requires Node 18+'
    } else {
        Add-Check 'Node.js' 'WARN' 'Not found; optional until a UI project is added (official UI template requires Node 18+)' $false
    }
} else {
    $nodeVersion = (& $nodeCommand.Source --version 2>$null | Select-Object -First 1)
    $nodeMajor = 0
    if ([string]$nodeVersion -match '^v([0-9]+)') {
        $nodeMajor = [int]$matches[1]
    }
    if ($nodeMajor -ge 18) {
        Add-Check 'Node.js' 'PASS' ([string]$nodeVersion) $uiProjectPresent
    } else {
        if ($uiProjectPresent) {
            Add-Check 'Node.js' 'FAIL' (([string]$nodeVersion) + '; the Phase 0 UI requires Node 18+')
        } else {
            Add-Check 'Node.js' 'WARN' (([string]$nodeVersion) + '; official UI template requires Node 18+') $false
        }
    }
}

$npmCommand = Get-Command npm -ErrorAction SilentlyContinue
if ($null -eq $npmCommand) {
    if ($uiProjectPresent) {
        Add-Check 'npm' 'FAIL' 'Not found; required to build the Phase 0 UI'
    } else {
        Add-Check 'npm' 'WARN' 'Not found; optional until a UI project is added' $false
    }
} else {
    $npmVersion = (& $npmCommand.Source --version 2>$null | Select-Object -First 1)
    Add-Check 'npm' 'PASS' ([string]$npmVersion) $uiProjectPresent
}

$msbuildCommand = Get-Command msbuild -ErrorAction SilentlyContinue
if ($null -ne $msbuildCommand) {
    Add-Check 'Build engine' 'PASS' ('MSBuild: ' + $msbuildCommand.Source)
} elseif ($usableSdkLines.Count -gt 0) {
    Add-Check 'Build engine' 'PASS' 'Provided by the installed .NET SDK'
} else {
    Add-Check 'Build engine' 'FAIL' 'Neither Visual Studio/MSBuild nor a usable .NET SDK was found'
}

$gamePath = $null
$gamePathSource = $null
$steamManifest = $null
$configuredGamePath = Get-ScopedEnvironmentValue 'CS2_GAME_PATH'
if ($null -ne $configuredGamePath) {
    $gamePath = $configuredGamePath.Value
    $gamePathSource = 'CS2_GAME_PATH (' + $configuredGamePath.Scope + ')'
} else {
    $localPropsPath = Join-Path $repoRoot 'local\Local.Build.props'
    if (Test-Path -LiteralPath $localPropsPath -PathType Leaf) {
        try {
            [xml]$localProps = Get-Content -LiteralPath $localPropsPath -Raw
            $pathNode = $localProps.SelectSingleNode('/Project/PropertyGroup/CS2GamePath')
            if ($null -ne $pathNode -and -not [string]::IsNullOrWhiteSpace($pathNode.InnerText)) {
                $gamePath = $pathNode.InnerText.Trim()
                $gamePathSource = 'ignored local/Local.Build.props'
            }
        } catch {
            Add-Check 'Local config' 'FAIL' ('Invalid XML: ' + $_.Exception.Message)
        }
    }

    if ([string]::IsNullOrWhiteSpace($gamePath)) {
        $steamDiscovery = Find-CS2ThroughSteam
        if ($null -ne $steamDiscovery) {
            $gamePath = $steamDiscovery.Path
            $steamManifest = $steamDiscovery.Manifest
            $gamePathSource = 'Steam library metadata'
        }
    }
}

if ([string]::IsNullOrWhiteSpace($gamePath)) {
    Add-Check 'CS2 game path' 'FAIL' 'Not resolved from CS2_GAME_PATH, local properties, or Steam metadata'
} elseif (-not (Test-Path -LiteralPath $gamePath -PathType Container)) {
    Add-Check 'CS2 game path' 'FAIL' ($gamePathSource + ' points to a missing directory: ' + $gamePath)
} elseif (-not (Test-Path -LiteralPath (Join-Path $gamePath 'Cities2.exe') -PathType Leaf)) {
    Add-Check 'CS2 game path' 'FAIL' ($gamePathSource + ' does not contain Cities2.exe: ' + $gamePath)
} else {
    $gamePath = (Resolve-Path -LiteralPath $gamePath).Path
    Add-Check 'CS2 game path' 'PASS' ($gamePathSource + ': ' + $gamePath)

    if ([string]::IsNullOrWhiteSpace($steamManifest)) {
        $steamApps = Split-Path -Parent (Split-Path -Parent $gamePath)
        $manifestCandidate = Join-Path $steamApps 'appmanifest_949230.acf'
        if (Test-Path -LiteralPath $manifestCandidate -PathType Leaf) {
            $steamManifest = $manifestCandidate
        }
    }

    $gameVersion = $null
    $localAppData = [Environment]::GetFolderPath('LocalApplicationData')
    $appDataRoot = Split-Path -Parent $localAppData
    $versionFile = Join-Path $appDataRoot 'LocalLow\Colossal Order\Cities Skylines II\version'
    if (Test-Path -LiteralPath $versionFile -PathType Leaf) {
        $gameVersion = (Get-Content -LiteralPath $versionFile -Raw).Trim()
    }

    $steamBuild = $null
    if (-not [string]::IsNullOrWhiteSpace($steamManifest) -and (Test-Path -LiteralPath $steamManifest -PathType Leaf)) {
        $manifestText = Get-Content -LiteralPath $steamManifest -Raw
        if ($manifestText -match '\x22buildid\x22\s+\x22([0-9]+)\x22') {
            $steamBuild = $matches[1]
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($gameVersion)) {
        $buildDetail = $gameVersion
        if (-not [string]::IsNullOrWhiteSpace($steamBuild)) {
            $buildDetail += '; Steam build ' + $steamBuild
        }
        Add-Check 'CS2 game build' 'PASS' $buildDetail
    } elseif (-not [string]::IsNullOrWhiteSpace($steamBuild)) {
        Add-Check 'CS2 game build' 'PASS' ('Steam build ' + $steamBuild)
    } else {
        Add-Check 'CS2 game build' 'WARN' 'Installed, but version/build metadata could not be read' $false
    }

    $managedPath = Join-Path $gamePath 'Cities2_Data\Managed'
    $requiredAssemblies = @(
        'Game.dll',
        'Unity.Entities.dll',
        'Unity.Collections.dll',
        'Unity.Mathematics.dll'
    )
    $missingAssemblies = @($requiredAssemblies | Where-Object { -not (Test-Path -LiteralPath (Join-Path $managedPath $_) -PathType Leaf) })
    if ($missingAssemblies.Count -eq 0) {
        Add-Check 'CS2 managed assemblies' 'PASS' ($managedPath + '; Game/Entities/Collections/Mathematics found')
    } else {
        Add-Check 'CS2 managed assemblies' 'FAIL' ('Missing: ' + ($missingAssemblies -join ', '))
    }

    $toolPath = Join-Path $gamePath 'Cities2_Data\Content\Game\.ModdingToolchain'
    $requiredToolFiles = @('Mod.props', 'Mod.targets', 'ColossalOrder.ModTemplate.1.0.0.nupkg')
    $missingToolFiles = @($requiredToolFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $toolPath $_) -PathType Leaf) })
    if ($missingToolFiles.Count -eq 0) {
        $targetDescription = 'official bundled toolchain found'
        try {
            [xml]$modProps = Get-Content -LiteralPath (Join-Path $toolPath 'Mod.props') -Raw
            $targetFramework = $modProps.SelectSingleNode('/Project/PropertyGroup/TargetFramework').InnerText
            $languageVersion = $modProps.SelectSingleNode('/Project/PropertyGroup/LangVersion').InnerText
            $targetDescription += '; target ' + $targetFramework + '; C# ' + $languageVersion
        } catch {
            $targetDescription += '; target metadata unreadable'
        }
        Add-Check 'CS2 modding references' 'PASS' $targetDescription
    } else {
        Add-Check 'CS2 modding references' 'FAIL' ('Missing: ' + ($missingToolFiles -join ', '))
    }
}

$requiredCsiiVariables = @(
    'CSII_TOOLPATH',
    'CSII_USERDATAPATH',
    'CSII_LOCALMODSPATH',
    'CSII_UNITYMODPROJECTPATH',
    'CSII_MODPOSTPROCESSORPATH',
    'CSII_MODPUBLISHERPATH',
    'CSII_ENTITIESVERSION',
    'CSII_MSCORLIBPATH'
)
$missingCsiiVariables = @($requiredCsiiVariables | Where-Object { $null -eq (Get-ScopedEnvironmentValue $_) })
if ($missingCsiiVariables.Count -eq 0) {
    Add-Check 'Official toolchain config' 'PASS' 'Required CSII_* values are available across Process/User/Machine scopes'
} else {
    Add-Check 'Official toolchain config' 'FAIL' ('Run/initialize the in-game Modding Toolchain; missing: ' + ($missingCsiiVariables -join ', '))
}

$pathSetUnity = Get-PathSetUnityVersionReadiness ([Environment]::GetEnvironmentVariable('CSII_UNITYVERSION', 'User'))
Add-Check 'Postprocessor Unity version' $(if ($pathSetUnity.Ready) { 'PASS' } else { 'FAIL' }) $pathSetUnity.Detail

$localConfigPath = Join-Path $repoRoot 'local\Local.Build.props'
if (Test-Path -LiteralPath $localConfigPath -PathType Leaf) {
    Add-Check 'Local config' 'PASS' 'Ignored local/Local.Build.props is present'
} elseif ($null -ne $configuredGamePath) {
    Add-Check 'Local config' 'PASS' ('Using CS2_GAME_PATH from ' + $configuredGamePath.Scope)
} else {
    Add-Check 'Local config' 'WARN' 'Using Steam discovery only; set CS2_GAME_PATH or create local/Local.Build.props' $false
}

if ($null -ne $gitCommand -and (Test-Path -LiteralPath (Join-Path $repoRoot '.git') -PathType Container)) {
    $localTrackedOutput = @(& $gitCommand.Source -C $repoRoot ls-files -- 'local/Local.Build.props')
    $localTracked = $localTrackedOutput.Count -gt 0
    & $gitCommand.Source -C $repoRoot check-ignore -q -- 'local/Local.Build.props' 2>$null
    $localIgnored = $LASTEXITCODE -eq 0
    if (-not $localTracked -and $localIgnored) {
        Add-Check 'Machine-local file safety' 'PASS' 'local/Local.Build.props is ignored and untracked'
    } else {
        Add-Check 'Machine-local file safety' 'FAIL' 'local/Local.Build.props must be ignored and untracked'
    }

    foreach ($researchArchive in @(Get-ChildItem -LiteralPath $repoRoot -Filter '*_ReverseEngineering.zip' -File)) {
        $archiveTrackedOutput = @(& $gitCommand.Source -C $repoRoot ls-files -- $researchArchive.Name)
        $archiveTracked = $archiveTrackedOutput.Count -gt 0
        & $gitCommand.Source -C $repoRoot check-ignore -q -- $researchArchive.Name 2>$null
        $archiveIgnored = $LASTEXITCODE -eq 0
        if (-not $archiveTracked -and $archiveIgnored) {
            Add-Check 'Research archive safety' 'PASS' 'Private archive is ignored and untracked'
        } else {
            Add-Check 'Research archive safety' 'FAIL' 'Private archive must be ignored and untracked'
        }
    }
}

Write-Host ''
Write-Host 'RealWorldImporter Environment Check'
Write-Host ''
foreach ($check in $checks) {
    Write-Host ('{0,-31} {1,-4}   {2}' -f $check.Name, $check.Status, $check.Detail)
}

$ready = -not $requiredFailure
Write-Host ''
Write-Host ('Environment ready: ' + $(if ($ready) { 'YES' } else { 'NO' }))

if ($NoExit) {
    return $ready
}

if ($ready) {
    exit 0
}

exit 1
