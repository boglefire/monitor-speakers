# 모니터 스피커 (MonitorSpeakers)

Windows에서 재생 장치 두 개(예: 모니터 두 대의 내장 스피커)를 한 쌍의 스테레오 스피커처럼 쓰게 해 주는 작은 트레이 프로그램입니다. 왼쪽 장치에서 왼쪽 소리, 오른쪽 장치에서 오른쪽 소리가 나고, 두 장치의 시간차와 소리 크기를 마이크로 자동으로 맞춥니다. Voicemeeter 같은 믹서 없이 이 일만 합니다.

*A small Windows tray app that turns two playback devices (for example the built-in speakers of two monitors) into one stereo pair, with microphone-based sync and level matching. UI is in Korean.*

## 필요한 것

- Windows 10/11
- [.NET 10 데스크톱 런타임](https://dotnet.microsoft.com/download/dotnet/10.0)
- [VB-CABLE](https://vb-audio.com/Cable/) (무료 가상 오디오 장치). Windows에는 소리 하나를 두 장치로 나눠 보내는 기능이 없어서, 소리를 받아 올 가상 장치가 하나 필요합니다.

## 설치와 사용

1. [Releases](../../releases)에서 `MonitorSpeakers.exe`를 받아 원하는 폴더에 둡니다.
2. VB-CABLE을 설치합니다.
3. `MonitorSpeakers.exe`를 실행하면 설정 창이 열립니다. **스피커** 칸에서 왼쪽·오른쪽으로 쓸 재생 장치를 고릅니다.
4. 앱이 Windows 기본 재생 장치를 `CABLE Input`으로 바꾸고, 그 소리를 두 장치로 나눠 보냅니다.
5. 마이크를 앉는 자리 가운데에 두고 **마이크로 싱크·크기 자동 맞추기**를 누르면 두 장치의 시간차와 소리 크기를 맞춥니다.

트레이 아이콘을 왼쪽 클릭하면 설정 창, 오른쪽 클릭하면 메뉴(켜기/끄기, 소리 방식, 장치, 자동 실행, 종료)가 열립니다. 설정은 exe 옆 `settings.json`, 기록은 `log.txt`에 남습니다.

앱을 끄거나 Windows를 종료하면 기본 재생 장치를 왼쪽 스피커로 되돌려, 앱 없이도 소리가 나게 합니다.

## 구조

```
앱들 → [CABLE Input] (Windows 기본 장치, 가상 장치 VB-CABLE)
            ↓
       [CABLE Output] → MonitorSpeakers.exe → 왼쪽 스피커 (왼쪽 소리)
                                           → 오른쪽 스피커 (오른쪽 소리)
```

- Windows 볼륨·볼륨 키·음소거가 그대로 작동합니다. 가상 장치가 하드웨어 볼륨을 내세우면 앱이 그 값을 읽어 직접 적용합니다(`TrayApp.OnTick`).
- 두 스피커는 같은 입력 시간표(`SourceClock`)에 각각 맞춥니다. 링 버퍼뿐 아니라 Windows 출력 대기열까지 합친 실제 지연을 목표값으로 유지하며, 평소에는 아주 조금(최대 ±0.2%) 빠르게·느리게 다시 샘플링하고 켤 때나 끊긴 뒤에는 정확한 위치에서 바로 시작합니다(`OutputChannel`).
- 소리 스레드는 Windows의 전문 오디오 등급(MMCSS "Pro Audio")으로 돌아서, 컴퓨터가 바빠도 좌우 시간차가 흔들리지 않습니다. CPU를 전부 쓰는 시험에서 일반 등급은 최대 31 ms까지 벌어졌고, 지금은 0.04 ms 안입니다.
- 싱크 값을 바꾸면 읽는 위치를 옮겨 바로 반영합니다. 늦출 때는 지난 소리를 다시 읽어서 무음 구간이 생기지 않습니다. 0.01 ms 단위로 설정됩니다.
- 장치가 꺼졌다 켜지면 2~3초 안에 다시 연결합니다.
- 소리 방식은 "넓은 스테레오"(왼쪽=왼쪽 소리, 오른쪽=오른쪽 소리)와 "두 스피커에서 같은 소리" 중에서 고릅니다.

## 자동 싱크와 소리 크기 맞추기 (마이크)

왼쪽·오른쪽 스피커에서 번갈아 30 ms짜리 처프(800→5000 Hz)를 0.3초 간격으로 6쌍 내고, 기본 마이크 녹음에서 정합 필터로 도착 시각을 샘플 이하(포물선 보간)까지 찾아 시간차를 잽니다. 같은 측정에서 두 처프의 봉우리 크기를 비교해 크기 차이(dB)를 구하고, 큰 쪽을 그만큼 줄입니다(키우지는 않음 — 찌그러짐 방지). 재고 → 적용 → 다시 재기를 최대 4번 반복합니다(`AutoSync.cs`).

만든 사람 환경(LG 모니터 두 대)에서 잰 예: 시간차 2.01 ms → 적용 후 남은 차이 −0.002 ms(측정 흔들림 0.03 ms), 크기 차이 2.08 dB → 남은 차이 0.01 dB.

## 지연

앱을 거치면 직접 재생보다 약 100 ms 늦어집니다(만든 사람 환경 측정). 대부분은 VB-CABLE 버퍼이고, 영상 시청에는 거의 느껴지지 않지만 게임이나 악기 연주에는 맞지 않을 수 있습니다.

| 구간 | 측정값 |
|---|---|
| 스피커 직접 재생 → 마이크 | 약 27 ms |
| 재생 → CABLE Output 도착 (VB-CABLE 3x512) | 약 55–70 ms |
| 앱 안 링 버퍼 + 출력 버퍼 (25/20 ms) | 약 80 ms |
| 앱 경유 전체 − 직접 | 약 100 ms (VB-CABLE 기본 7168일 때 약 130 ms) |

- 앱 버퍼를 15/10 ms 이하로 줄이면 끊김이 생겨 기본 25/20 ms를 씁니다. 소리가 끊기면 설정 창의 버퍼를 늘리세요.
- VB-CABLE 지연을 줄이려면 VB-CABLE 제어판(관리자 권한)에서 3x512를 고르세요. 3x256 이하는 소리가 깨졌습니다.
- 여유 버퍼는 6 ms를 더해 시작하고, 그래도 소리가 끊기면 5 ms씩 스스로 늘려 기억합니다(`AutoBufferMs`).
- 설정 창 아래의 "지연"은 앱 버퍼와 Windows 출력 대기열을 합친 값입니다. "좌우 어긋남"은 설정한 싱크에서 벗어난 정도입니다.

## 빌드

```powershell
cd MonitorSpeakers
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o ..\app
```

`update_app.ps1`은 다시 빌드해 실행 중인 앱을 바꿔 끼웁니다. `switch_to_app.ps1`은 Voicemeeter 자동 실행을 끄고 이 앱을 자동 실행으로 등록합니다.

## 자체 시험 명령

결과는 exe 옆 텍스트 파일에 남습니다.

- `--list` → `devices.txt`: 장치·형식·볼륨 지원 목록
- `--selftest-single "<장치>"` → `selftest_single.txt`: 싱크 설정이 샘플 단위로 정확히 반영되는지
- `--selftest "<장치1>" "<장치2>" <초>` → `selftest.txt`: 서로 다른 장치 두 개로 오래 돌릴 때 끊김·버퍼 안정성
- `--probe` → `probe.txt`: 실제 장치로 작은 1 kHz 시험음(왼쪽만/오른쪽만)을 내고 루프백으로 재서 좌우 나눔·볼륨·음소거를 확인(소리가 잠깐 남)
- 지연 측정: `--latency`, `--latency-matrix`, `--split`, `--cable`, `--stability cap,out,buf 초`
- 싱크 유지 시험(앱을 끄고 실행, `mic`을 붙이면 마이크로도 잼): `--load 초 [mic]`(CPU를 바쁘게 했을 때), `--starts 횟수 [mic]`(여러 번 새로 켰을 때), `--hold 횟수 쉬는초`(켜 둔 채 시간이 지날 때)
- `--watch 횟수 쉬는초`(앱을 켠 채 실행): 지금 켜져 있는 앱의 좌우 시간차를 마이크로 지켜봄

## 라이선스

MIT. [NAudio](https://github.com/naudio/NAudio)(MIT)를 씁니다.
