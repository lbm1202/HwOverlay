# HwOverlay

화면 오른쪽 위에 CPU·GPU 상태를 두 줄로 띄우는 가벼운 Windows 오버레이.

```
CPU   3 %  57.3 °C   812 MHz  1.045 V  40.9 W
GPU   4 %  43.6 °C  2602 MHz  0.855 V  19.5 W
```

NVIDIA 앱 오버레이를 대체하려고 만들었다. NVIDIA 오버레이는 GPU 전력을 "오버레이를 켠 뒤의 평균"으로 보여주고, 메모리를 약 480 MB 쓴다. HwOverlay는 약 20 MB다.

## 요구 사항

- Windows 10/11 x64, .NET Framework 4.x (Windows에 기본 포함)
- [HWiNFO](https://www.hwinfo.com/) 실행 중, 설정에서 **Shared Memory Support** 켜기

## 빌드

```
build.cmd
```

.NET Framework에 들어 있는 `csc.exe`로 `HwOverlay.exe`를 만든다. SDK 설치는 필요 없다. 실행 중인 HwOverlay가 있으면 먼저 종료한다.

## 사용법

- `HwOverlay.exe` 실행. 이미 실행 중이면 두 번째 실행은 무시된다.
- **Alt+R**: 표시/숨기기. 숨김 상태는 다음 실행 때도 유지된다(`HwOverlay.hidden`).
- 트레이 아이콘: 왼쪽 클릭으로 표시/숨기기. 우클릭 메뉴에서 "Windows 시작 시 실행"(HKCU Run)과 종료.
- `HwOverlay.exe --quit`: 실행 중인 오버레이 종료.

## 표시 값

| 항목 | CPU | GPU |
|---|---|---|
| 사용률 | Total CPU Usage | GPU Core Load |
| 온도 | CPU (Tctl/Tdie) → CPU Package | GPU Temperature |
| 클럭 | 가장 바쁜 스레드의 유효 클럭 (없으면 최고 코어 클럭) | GPU Clock |
| 전압 | CPU VDDCR_VDD (SVI3) → SVI2 → Vcore → CPU DLVRin Vcore (Intel) | GPU Core Voltage |
| 전력 | CPU Package Power → CPU PPT | GPU Power |

HWiNFO의 원래 영어 라벨로 값을 찾기 때문에 HWiNFO 표시 언어와 상관없다. HWiNFO가 센서 순서를 바꾸면 자동으로 다시 찾는다.

온도 색: CPU는 85 °C부터 노랑, 92 °C부터 빨강. GPU는 80 °C와 87 °C.

## 동작

- 주 모니터의 오른쪽 위에 붙는다. 0.5초마다, 그리고 해상도·배율 변경 알림을 받을 때마다 다시 배치한다. 크기는 Windows 배율을 따른다.
- 클릭은 뒤 창으로 통과하고, 포커스를 가져가지 않으며, 작업 표시줄과 Alt+Tab에 나오지 않는다.
- HWiNFO를 따라간다. HWiNFO가 없으면 숨어 있다가 켜지면 나타나고, HWiNFO가 종료되면 바로 사라진다. HWiNFO가 없을 때 Alt+R을 누르면 "HWiNFO 꺼져 있음"을 3초 띄운다.
- HWiNFO가 응답하지 않거나 공유 메모리를 끄면 상태 문구를 띄운다.
- 독점 전체 화면 게임 위에는 뜨지 않는다. 테두리 없는 창 모드에서는 보인다.
- 오류와 상태 변화는 `HwOverlay.log`에 남는다.

## 조정

`HwOverlay.cs`의 `BaseEmPx`(100 % 배율 기준 글자 크기), `Theme`(색, 배경 투명도)를 바꾸고 `build.cmd`를 다시 실행한다.
