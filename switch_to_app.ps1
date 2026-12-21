# Voicemeeter -> MonitorSpeakers 전환 (사용자 실제 환경에서 실행)
$ErrorActionPreference = 'Continue'
$log = Join-Path $PSScriptRoot 'switch_log.txt'
function W($m) { $l = "$(Get-Date -Format 'HH:mm:ss') $m"; Write-Host $l; Add-Content $log $l }

$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$props = Get-ItemProperty $run
foreach ($p in $props.PSObject.Properties) {
    if ($p.Name -notlike 'PS*' -and ("$($p.Value)" -match 'voicemeeter|VoicemeeterMacroButtons')) {
        W "Voicemeeter autostart found: $($p.Name) = $($p.Value) -> removed (backup in log)"
        Remove-ItemProperty $run -Name $p.Name
    }
}

$vm = Get-Process | Where-Object { $_.Name -match 'voicemeeter|VoicemeeterMacroButtons' }
foreach ($x in $vm) {
    W "closing $($x.Name)"
    $null = $x.CloseMainWindow(); if (-not $x.WaitForExit(4000)) { Stop-Process -Id $x.Id -Force; W "forced $($x.Name)" }
}

$exe = Join-Path $PSScriptRoot 'app\MonitorSpeakers.exe'
Set-ItemProperty $run -Name 'MonitorSpeakers' -Value "`"$exe`""
W "autostart registered: $exe"
if (-not (Get-Process MonitorSpeakers -ErrorAction SilentlyContinue)) { Start-Process $exe; W 'app started' }
Start-Sleep 3
Get-Content (Join-Path $PSScriptRoot 'app\log.txt') -Tail 8 | ForEach-Object { W "app: $_" }
W 'DONE'
