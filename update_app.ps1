# 새 빌드로 교체하고 다시 실행한다 (사용자 실제 환경에서 실행)
#   -show   교체 뒤 설정 창을 연다
#   -nostart 교체만 하고 실행하지 않는다
$root = $PSScriptRoot
$app = Join-Path $root 'app'
$exe = Join-Path $app 'MonitorSpeakers.exe'
dotnet publish (Join-Path $root 'MonitorSpeakers') -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o (Join-Path $root 'publish_tmp') | Select-Object -Last 1
# 켜져 있으면 메뉴의 '종료'처럼 끈다(기본 장치를 왼쪽 스피커로 되돌림). 5초 안에 안 꺼지면 강제로 끈다.
if (Get-Process MonitorSpeakers -ErrorAction SilentlyContinue) {
    if (Test-Path $exe) { Start-Process $exe -ArgumentList '--quit' }
    for ($i = 0; $i -lt 50 -and (Get-Process MonitorSpeakers -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }
    Get-Process MonitorSpeakers -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep 1
}
Copy-Item (Join-Path $root 'publish_tmp\MonitorSpeakers.exe') $app -Force
Remove-Item (Join-Path $root 'publish_tmp') -Recurse -Force
if ($args -notcontains '-nostart') {
    Start-Process $exe
    Start-Sleep 3
    if ($args -contains '-show') { Start-Process $exe }
}
Get-Content (Join-Path $app 'log.txt') -Tail 5
'UPDATED'
