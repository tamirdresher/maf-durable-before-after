# Builds the preview Microsoft.Agents.AI.DurableTask packages into ./packages
# from the public source at their release tags (they are not on nuget.org yet).
$ErrorActionPreference = 'Stop'

$versions = '1.16.0-preview.261029.1', '1.16.0-preview.260922.1'
$repo = 'https://github.com/microsoft/agent-framework-durable-extension.git'
$work = Join-Path ([IO.Path]::GetTempPath()) 'dafx-src'
$out = Join-Path $PSScriptRoot 'packages'

foreach ($v in $versions) {
    $dir = Join-Path $work $v
    if (-not (Test-Path $dir)) {
        git clone --quiet --depth 1 --branch "v$v" $repo $dir
    }

    $project = Join-Path $dir 'dotnet/src/Microsoft.Agents.AI.DurableTask'
    dotnet build $project -c Release -p:Version=$v
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed for $v" }

    dotnet pack $project -c Release --no-build -o $out -p:Version=$v
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed for $v" }
}

Write-Host "Packages written to $out"
