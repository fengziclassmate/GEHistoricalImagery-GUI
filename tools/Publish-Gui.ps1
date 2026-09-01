param(
    [string]$DotNetPath = "dotnet",
    [string]$OutputDirectory = ""
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $repo "artifacts/publish/gui-0.7.1"
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $output) -and (Get-ChildItem -LiteralPath $output -Force | Select-Object -First 1)) {
    throw "Output directory must be empty. Existing releases will not be overwritten: $output"
}
$project = Join-Path $repo "src/GEHistoricalImagery.Gui/GEHistoricalImagery.Gui.csproj"
& $DotNetPath publish $project -c Release -r win-x64 --self-contained true -m:1 -nodeReuse:false "-p:PublishAot=false" "-p:PublishTrimmed=false" "-p:RestoreSources=https://api.nuget.org/v3/index.json" -o $output
if ($LASTEXITCODE -ne 0) { throw "GUI publish failed with exit code $LASTEXITCODE." }
Copy-Item -LiteralPath (Join-Path $repo "LICENSE.txt") -Destination $output
Copy-Item -LiteralPath (Join-Path $repo "docs/gui-migration-0.7.1.md") -Destination (Join-Path $output "MIGRATION.md")
Write-Output (Join-Path $output "GEHistoricalImagery.Gui.exe")
