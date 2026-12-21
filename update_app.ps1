# 새 빌드로 교체하고 다시 실행한 뒤 설정 창을 연다 (사용자 실제 환경에서 실행)
$root = $PSScriptRoot
$app = Join-Path $root 'app'
dotnet publish (Join-Path $root 'MonitorSpeakers') -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o (Join-Path $root 'publish_tmp') | Select-Object -Last 1
Get-Process MonitorSpeakers -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 1
Copy-Item (Join-Path $root 'publish_tmp\MonitorSpeakers.exe') $app -Force
Remove-Item (Join-Path $root 'publish_tmp') -Recurse -Force
Start-Process (Join-Path $app 'MonitorSpeakers.exe')
Start-Sleep 3
if ($args -contains '-show') { Start-Process (Join-Path $app 'MonitorSpeakers.exe') }
Get-Content (Join-Path $app 'log.txt') -Tail 5
'UPDATED'
