[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repository = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repository 'src/AiGateway.Client/AiGateway.Client.csproj'
$destination = Join-Path $repository 'artifacts/packages'
$null = New-Item -ItemType Directory -Path $destination -Force

& dotnet pack $project --configuration Release
if ($LASTEXITCODE -ne 0) {
    throw 'Client package build failed.'
}

$assetsPath = Join-Path $repository 'src/AiGateway.Client/obj/project.assets.json'
$assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json -AsHashtable
foreach ($library in $assets.libraries.GetEnumerator()) {
    if ($library.Value.type -ne 'package') {
        continue
    }

    $name, $version = $library.Key.Split('/')
    $fileName = "$($name.ToLowerInvariant()).$version.nupkg"
    $source = $null
    foreach ($folder in $assets.packageFolders.Keys) {
        $candidate = Join-Path (Join-Path $folder $library.Value.path) $fileName
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $source = $candidate
            break
        }
    }

    if ($null -eq $source) {
        throw "Restored dependency archive is missing: $fileName"
    }

    Copy-Item -LiteralPath $source -Destination (Join-Path $destination $fileName) -Force
}

Write-Output "Local client package and restored SDK dependencies are ready in $destination. Nothing was uploaded."
