param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\dist')
)
$ErrorActionPreference = 'Stop'
$Version = $Version.TrimStart('v')
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version.' }
$root = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
$stage = Join-Path $output 'publish-win-x64'
$archive = Join-Path $output "HistoryManager-$Version-win-x64.zip"
New-Item -ItemType Directory -Force -Path $output | Out-Null
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
if (Test-Path $archive) { Remove-Item -Force $archive }
try {
    dotnet publish (Join-Path $root 'src/HistoryManager.App/HistoryManager.App.csproj') -c Release -r win-x64 --self-contained true "-p:Version=$Version" "-p:InformationalVersion=$Version" -p:DebugType=None -p:DebugSymbols=false -o $stage --disable-build-servers
    if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }
    foreach ($required in @('HistoryManager.App.exe', 'HistoryManager.Agent.exe', 'HistoryManager.Agent.dll', 'HistoryManager.Agent.runtimeconfig.json', 'HistoryManager.Agent.deps.json')) {
        if (-not (Test-Path (Join-Path $stage $required))) { throw "Missing required output: $required" }
    }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $archive -CompressionLevel Optimal
    Write-Host "Packaged $archive"
} finally {
    if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
}
