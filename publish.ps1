<#
  Builds a distributable Fetchly.
    .\publish.ps1                 framework-dependent (needs the .NET 8 Desktop Runtime), small, in dist\Fetchly
    .\publish.ps1 -Mode self      self-contained single file (no runtime needed, ~150 MB), in dist\Fetchly-standalone
#>
param([ValidateSet('fx', 'self')][string]$Mode = 'fx')

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'src\Fetchly.App\Fetchly.App.csproj'

if ($Mode -eq 'fx') {
    $out = Join-Path $root 'dist\Fetchly'
    dotnet publish $project -c Release -r win-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false -o $out
} else {
    $out = Join-Path $root 'dist\Fetchly-standalone'
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $out
}
if ($LASTEXITCODE -ne 0) { throw "publish failed" }
Write-Host "Published to $out"
