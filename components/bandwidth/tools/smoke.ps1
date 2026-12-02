param([string]$ExecutablePath='', [switch]$Managed)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$exe=if($ExecutablePath){[IO.Path]::GetFullPath($ExecutablePath)}else{Join-Path $repo 'components/bandwidth/src/Xke.BandwidthHost/bin/Debug/net10.0/Xke.BandwidthHost.exe'}
$root=Join-Path $repo ('artifacts/bandwidth/smoke-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -Force | Out-Null
function ProxySnapshot {
 $key=Get-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
 $out=[ordered]@{}
 foreach($name in @('ProxyEnable','ProxyServer','ProxyOverride','AutoConfigURL')) {$out[$name]=$key.GetValue($name)}
 return ($out | ConvertTo-Json -Compress)
}
$before=ProxySnapshot
& $exe init --data $root
if($LASTEXITCODE -ne 0){throw 'init failed'}
& $exe validate --data $root
if($LASTEXITCODE -ne 0){throw 'validate failed'}
$stdout=Join-Path $root 'host.stdout.log';$stderr=Join-Path $root 'host.stderr.log'
$previousToken=$env:XKE_BANDWIDTH_CONTROL_TOKEN
$testToken=if($Managed){[Guid]::NewGuid().ToString('N')}else{$null}
try {
 if($Managed){$env:XKE_BANDWIDTH_CONTROL_TOKEN=$testToken}
 $p=Start-Process $exe -ArgumentList @('serve','--data',('"'+$root+'"')) -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
} finally {
 if($null -eq $previousToken){Remove-Item Env:XKE_BANDWIDTH_CONTROL_TOKEN -ErrorAction SilentlyContinue}else{$env:XKE_BANDWIDTH_CONTROL_TOKEN=$previousToken}
}
try {
 $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFullPath($root).ToUpperInvariant())))
 $pipe=[IO.Pipes.NamedPipeClientStream]::new('.',('xke-bandwidth-'+$hash.Substring(0,24)),[IO.Pipes.PipeDirection]::InOut,[IO.Pipes.PipeOptions]::CurrentUserOnly)
 $pipe.Connect(10000)
 $writer=[IO.StreamWriter]::new($pipe,[Text.UTF8Encoding]::new($false),1024,$true);$writer.AutoFlush=$true
 $reader=[IO.StreamReader]::new($pipe,[Text.Encoding]::UTF8,$false,1024,$true)
 function Request($operation,$extra=@{}) {
  $request=@{protocol_version=1;operation=$operation};if($Managed){$request.token=$testToken};foreach($k in $extra.Keys){$request[$k]=$extra[$k]}
  $writer.WriteLine(($request | ConvertTo-Json -Compress -Depth 10));return ($reader.ReadLine() | ConvertFrom-Json)
 }
 if($Managed){
  $writer.WriteLine('{"protocol_version":1,"operation":"status","token":"wrong"}')
  $rejected=$reader.ReadLine() | ConvertFrom-Json
  if($rejected.ok){throw 'Wrong control capability was accepted'}
 }
 $hello=Request 'hello';if(-not $hello.ok -or $hello.data.protocol_version -ne 1){throw 'handshake failed'}
 $status=Request 'status';if(-not $status.ok -or $status.data.running -or $status.data.state -ne 'unconfigured'){throw 'bad initial state'}
 $start=Request 'start';if($start.ok){throw 'unconfigured start falsely succeeded'}
 $invalid=Request 'save' @{config=@{local_ips=@('198.18.1.2')}};if($invalid.ok){throw 'fake-ip accepted'}
 $status=Request 'status';if(-not $status.ok){throw 'invalid request killed control plane'}
 $bye=Request 'shutdown';if(-not $bye.ok){throw 'shutdown failed'}
 $reader.Dispose();$writer.Dispose();$pipe.Dispose()
 if(-not $p.WaitForExit(10000)){throw 'host did not stop'}
 if($p.ExitCode -ne 0){throw ('host exit code '+$p.ExitCode)}
 if((ProxySnapshot) -ne $before){throw 'system proxy unexpectedly changed'}
 if(Test-Path (Join-Path $root 'proxy-recovery.json')){throw 'unexpected recovery journal'}
 $watchers=Get-CimInstance Win32_Process -Filter "Name='Xke.BandwidthHost.exe'" | Where-Object {$_.CommandLine -like ('*'+$root+'*')}
 if(@($watchers).Count -gt 0){
  foreach($w in $watchers){$process=Get-Process -Id $w.ProcessId -ErrorAction SilentlyContinue;if($process -and -not $process.WaitForExit(10000)){throw 'orphan watchdog'}}
 }
 @{ok=$true;protocol=1;system_proxy_unchanged=$true;host_exit=$p.ExitCode;cases=7} | ConvertTo-Json | Set-Content (Join-Path $root 'result.json') -Encoding utf8
 Write-Output 'Pipe smoke passed; unconfigured start rejected, invalid config isolated, graceful shutdown/no orphan process, system proxy unchanged.'
} finally {
 if(-not $p.HasExited){$p.Kill();$p.WaitForExit()}
}
