param(
 [Parameter(Mandatory=$true)][string]$PackageDirectory,
 [Parameter(Mandatory=$true)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSha256,
 [ValidateSet('Debug','Release')][string]$Configuration='Debug'
)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$package=[IO.Path]::GetFullPath($PackageDirectory)
$source=Join-Path $package 'Xke.BandwidthHost.exe'
foreach($entry in Get-ChildItem -LiteralPath $package -Force){
 if($entry.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Linked package entry forbidden'}
 if($entry.Name -cnotin @('Xke.BandwidthHost.exe','component.json') -or $entry.PSIsContainer){throw 'Only a standalone single-file package is accepted'}
}
for($current=Get-Item $package;$null -ne $current;$current=$current.Parent){if($current.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Linked package path forbidden'}}
if((Get-FileHash $source -Algorithm SHA256).Hash -ine $ExpectedSha256){throw 'Component differs from explicitly approved digest'}
$destination=Join-Path $repo "src/Xke.DesktopHost/bin/$Configuration/net8.0-windows/components/bandwidth"
if(Test-Path $destination){
 foreach($entry in Get-ChildItem $destination -Force){if($entry.PSIsContainer -or $entry.Attributes -band [IO.FileAttributes]::ReparsePoint -or $entry.Name -cnotin @('Xke.BandwidthHost.exe','component.json')){throw 'Destination contains unrelated files or links'}}
}
$env:DOTNET_CLI_HOME=Join-Path $repo '.dotnet_cli'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
# Pin comes from this explicit build invocation, never from component.json at runtime.
dotnet build (Join-Path $repo 'src/Xke.DesktopHost/Xke.DesktopHost.csproj') -c $Configuration --no-restore "-p:BandwidthComponentSha256=$ExpectedSha256" -v minimal
if($LASTEXITCODE -ne 0){throw 'Pinned desktop build failed; component not staged'}
New-Item -ItemType Directory -Force -Path $destination | Out-Null
Copy-Item -LiteralPath $source -Destination (Join-Path $destination 'Xke.BandwidthHost.exe') -Force
if(Test-Path (Join-Path $package 'component.json')){Copy-Item (Join-Path $package 'component.json') (Join-Path $destination 'component.json') -Force}
if((Get-FileHash (Join-Path $destination 'Xke.BandwidthHost.exe') -Algorithm SHA256).Hash -ine $ExpectedSha256){throw 'Staged digest mismatch'}
Write-Output "Approved component staged in local $Configuration desktop output. No installed XKE, data, IP, proxy or routes modified."
Write-Output 'A subsequent build without BandwidthComponentSha256 intentionally disables component trust; rerun this script to reproduce the opt-in local build.'
