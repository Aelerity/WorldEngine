[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$failures = New-Object System.Collections.Generic.List[string]

function Read-ProjectXml {
    param([string]$RelativePath)

    $path = Join-Path $repoRoot $RelativePath
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        $script:failures.Add('Missing project: ' + $RelativePath)
        return $null
    }

    try {
        return [xml](Get-Content -LiteralPath $path -Raw)
    } catch {
        $script:failures.Add('Invalid project XML: ' + $RelativePath)
        return $null
    }
}

$gameIndependentProjects = @(
    'src\WorldEngine.Core\WorldEngine.Core.csproj'
)

$forbiddenReferencePrefixes = @(
    'Game',
    'Colossal',
    'Unity.Entities',
    'Unity.Collections',
    'Unity.Mathematics',
    'UnityEngine'
)

foreach ($relativePath in $gameIndependentProjects) {
    $project = Read-ProjectXml $relativePath
    if ($null -eq $project) {
        continue
    }

    foreach ($reference in @($project.SelectNodes('//Reference'))) {
        $include = [string]$reference.Include
        foreach ($prefix in $forbiddenReferencePrefixes) {
            if ($include.StartsWith($prefix, [StringComparison]::Ordinal)) {
                $failures.Add($relativePath + ' has forbidden reference: ' + $include)
            }
        }
    }
}

$geoCorePath = Join-Path $repoRoot 'src\WorldEngine.Core'
$geoSourceFiles = @(Get-ChildItem -LiteralPath $geoCorePath -Recurse -Filter '*.cs' -File -ErrorAction SilentlyContinue)
foreach ($sourceFile in $geoSourceFiles) {
    $hits = @(Select-String -LiteralPath $sourceFile.FullName -Pattern '^\s*using\s+(Game|Colossal|Unity\.(Entities|Collections|Mathematics)|UnityEngine)' -CaseSensitive)
    foreach ($hit in $hits) {
        $failures.Add($sourceFile.FullName + ':' + $hit.LineNumber + ' has a forbidden CS2/Unity using directive')
    }
}


if ($failures.Count -gt 0) {
    Write-Host 'WorldEngine Architecture Check'
    foreach ($failure in $failures) {
        Write-Host ('FAIL  ' + $failure)
    }
    exit 1
}

Write-Host 'WorldEngine Architecture Check'
Write-Host 'PASS  WorldEngine.Core contains no direct CS2/Unity references.'
exit 0
