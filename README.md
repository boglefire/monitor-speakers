# 모니터 스피커 (MonitorSpeakers)

모니터 두 대(LG HDR 4K 왼쪽·오른쪽)의 내장 스피커를 한 쌍의 스피커처럼 쓰게 해 주는 작은 트레이 프로그램입니다. Voicemeeter Banana를 대신합니다.

## 구조

```
앱들 → [CABLE Input] (Windows 기본 장치, 가상 장치 VB-CABLE)
            ↓
       [CABLE Output] → MonitorSpeakers.exe → LG 왼쪽 모니터 (왼쪽 소리)
                                           → LG 오른쪽 모니터 (오른쪽 소리)
```

- 가상 장치는 VB-CABLE(무료, vb-audio.com)입니다. Windows에는 소리 하나를 두 장치로 나눠 보내는 기능이 없어서, 소리를 받을 가상 장치가 하나 필요합니다.
- Windows 볼륨·볼륨 키·음소거가 그대로 작동합니다. 가상 장치가 하드웨어 볼륨을 내세우면 앱이 그 값을 읽어 직접 적용합니다(`TrayApp.OnTick`).
- 두 모니터 시계가 미세하게 달라도 시간이 벌어지지 않도록, 출력마다 버퍼 양을 목표값으로 유지하며 아주 조금(최대 ±0.5%) 빠르게·느리게 다시 샘플링합니다(`OutputChannel`).
- 싱크 값을 바꾸면 읽는 위치를 옮겨 바로 반영합니다. 늦출 때는 지난 소리를 다시 읽어서 무음 구간이 생기지 않습니다.
- 앱을 끄거나(트레이 메뉴 → 종료/켜기 해제) 앱이 비정상 종료되면 기본 장치를 왼쪽 모니터로 되돌립니다.
- 모니터가 꺼졌다 켜지면 2~3초 안에 다시 연결합니다.

## 자동 싱크 (마이크)

설정 창의 "마이크로 자동 맞추기"는 왼쪽·오른쪽 모니터에서 번갈아 30ms짜리 처프(800→5000Hz)를 0.3초 간격으로 6쌍 내고, 기본 마이크 녹음에서 정합 필터로 도착 시각을 샘플 이하(포물선 보간)까지 찾아 시간차를 잽니다. 재고 → 적용 → 다시 재기를 최대 3번 반복합니다(`AutoSync.cs`). 싱크는 0.01ms 단위로 설정·적용됩니다(읽는 위치를 소수 샘플까지 옮김).

2026-12-21 실제 결과: 1회차 2.01ms 측정 → 적용 → 2회차 남은 차이 −0.002ms, 측정 흔들림 0.03ms, 시험음 대 잡음 약 870배.

## 사용

- 트레이 아이콘 왼쪽 클릭: 설정 창(상태, 소리 방식, 싱크 자동/수동 맞추기, 버퍼, 자동 실행). 화면 배율에 맞게 자동 배치.
- 오른쪽 클릭: 켜기/끄기, 넓은 스테레오 ↔ 두 모니터 같은 소리, 장치 고르기, 왼쪽/오른쪽 바꾸기, Windows 시작 시 자동 실행, 종료.
- 설정은 exe 옆 `settings.json`, 기록은 `log.txt`.

## 빌드·배포

```powershell
cd MonitorSpeakers
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o ..\app
```

.NET 10 데스크톱 런타임이 필요합니다(설치되어 있음). 실행 파일: `app\MonitorSpeakers.exe`.

## 자체 시험

소리가 나지 않는 장치로 확인합니다. 결과는 exe 옆 텍스트 파일에 남습니다.

- `MonitorSpeakers.exe --list` → `devices.txt`: 장치·형식·볼륨 지원 목록
- `MonitorSpeakers.exe --selftest-single "Realtek Digital Output"` → `selftest_single.txt`: 싱크 설정이 정확히 반영되는지(샘플 단위)
- `MonitorSpeakers.exe --selftest "Realtek Digital Output" "Voicemeeter In 5" 80` → `selftest.txt`: 서로 다른 장치 두 개로 오래 돌릴 때 끊김·버퍼 안정성

- `MonitorSpeakers.exe --probe` → `probe.txt`: 실제 기본 장치로 작은 1kHz 시험음(왼쪽만/오른쪽만)을 내고 두 모니터를 루프백으로 재서 좌우 나눔·볼륨·음소거를 확인(소리가 잠깐 남)

2026-12-21 결과: 싱크 설정 +30/−20/+3 ms → 측정 +30.3/−19.8/+3.2 ms. 80초 동안 끊김 0회. 실제 모니터: 왼쪽 소리→왼쪽 모니터만, 오른쪽 소리→오른쪽 모니터만, Windows 볼륨 −10.5 dB → 출력 0.298배(이론값 0.299), 음소거 → 0.

## 설치 상태 (2026-12-21)

- VB-CABLE 설치(`C:\Program Files\VB\CABLE`), Voicemeeter 삭제.
- 자동 실행: `HKCU\...\Run\MonitorSpeakers`.
- 전환에 쓴 스크립트: `switch_to_app.ps1`. 새 빌드 교체: `update_app.ps1` (사용자 터미널에서 실행해야 자동 실행 레지스트리가 실제로 바뀜).
