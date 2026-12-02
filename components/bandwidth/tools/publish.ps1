param([string]$OutputDirectory = '')
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$env:DOTNET_CLI_HOME=Join-Path $repo '.dotnet_cli'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
if(-not $OutputDirectory){$OutputDirectory=Join-Path $repo ('artifacts/bandwidth/packages/'+(Get-Date -Format 'yyyyMMdd-HHmmss'))}
$OutputDirectory=[IO.Path]::GetFullPath($OutputDirectory)
if(Test-Path $OutputDirectory){throw 'Component output must be new; existing package is never overwritten'}
dotnet publish (Join-Path $repo 'components/bandwidth/src/Xke.BandwidthHost/Xke.BandwidthHost.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $OutputDirectory
if($LASTEXITCODE -ne 0){throw 'Component publish failed'}
$exe=Join-Path $OutputDirectory 'Xke.BandwidthHost.exe'
if(-not(Test-Path $exe)){throw 'Component executable missing'}
@{ component_id='xke.bandwidth'; component_version='0.2.0'; protocol_version=1; architecture='win-x64'; entry='Xke.BandwidthHost.exe'; sha256=(Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant(); signed=$false; capabilities=@('http','socks5_connect','source_binding','round_robin','least_conn','weighted','random','system_proxy','named_pipe','address_management'); address_management='uac_on_demand'; udp_supported=$false } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $OutputDirectory 'component.json') -Encoding utf8
Write-Output "Component package: $OutputDirectory"
Write-Output 'Manifest hash is integrity metadata, NOT a trusted signature. XKE must not execute arbitrary discovered files based on this manifest alone.'
