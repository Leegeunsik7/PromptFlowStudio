# STATUS (2026-12-24) 📸 포토 스토리 36차 — 실 깊이 모델(V2 Small · CUDA) 검증 · 러너 CUDA 로드 수정 · 입력 준비 병렬화 기각
## 기준
- 35차 bad8185 · 22e598e push 완료(master = origin/master = origin/main = 22e598e) · 36차 f06b236 = 러너 스크립트 수정 · **push 안 함**
## 1단계 — 35차 전수 실패 2건 격리
- `ServiceLifecycleTests.InteractiveReactionEngine_ReconnectThenDisconnect…` · `LocalVlmHttpClientTests.Timeout_ReturnsNull…`: 저병렬(`MaxCpuCount=2` · `MaxParallelThreads=2`) 묶음 85/85 1회 + 2건 단독 2/2 × 5회 통과 → 판정 = 다른 세션 부하 경합(코드 무수정) · 이번 전수에서도 통과
## 2단계 — Depth Anything V2 Small ONNX 실검증(원본 `외관촬영` 9컷 · RTX 5050 8151 MiB)
- 환경: 전용 venv(onnxruntime-gpu 1.32.0 + pip CUDA/cuDNN) · 모델 onnx-community/depth-anything-v2-small(apache-2.0) `model_fp16.onnx` · `model.onnx`
- **결함 수정(f06b236)**: `ort.preload_dlls()` 없으면 CUDA 로드 실패 → 조용히 CPU(2.585초/장). 호출 후 CUDAExecutionProvider(0.059초 · fp16 파일 0.032초/장, 518×770 정상 상태)
- 모델 칸 9/9 생성 · 실패 0: fp16 파일 10.48초 · VRAM 피크 468 MiB / fp32 파일 13.46초 · 1232 MiB · 두 파일 출력 차 평균 0.07~0.24(8비트)
- 마스터 렌더(다른 세션 부하 중 CPU 97~100%): 휴리스틱 21.76초 · 모델 20.47초 · 둘 다 533/533 프레임 · −14.1 LUFS · TP −2.5 dBTP · 납품 통과(재렌더 −14.3 · −3.4)
- 모델 깊이 컷 5개 = `split=3` · overlay 3 · 구간 38 · 115(3레이어) / 휴리스틱 = overlay 2. 같은 프레임 확대 비교에서 이중 윤곽 사라짐(육안)
- **표시 한계**: 완료 문구는 두 경우 모두 `🧠 깊이 맵 2.5D 5컷` · 상태는 `사이드카 5컷` — 3레이어 · 모델 출처가 문구로 구분되지 않음(미수정)
- 캐시 키: 깊이 없는 컷 00 · 04 · 08 인자는 두 렌더에서 출력 폴더 경로만 다름 · `|src:model` 분리는 35차 단위 테스트 통과로 확인(실 렌더 키 직접 대조는 안 함)
- 3레이어 비용(제품 인자 단독 ABBA 2라운드 · 컷 02): CPU 중앙값 5.969 → 6.617초 · 실시간 2.045 → 2.332초. 렌더 중 컷당 11.5~12.0초는 동시 실행 경합
## 3단계 — 개선 1건 시도: 깊이 입력 PNG 준비 병렬화(직렬 → 최대 4) **기각 · 롤백**
- 병목 선정: 깊이 일괄 10.48초 중 입력 준비 직렬 2.14~2.32초(단독 병렬 0.93~1.29초 · 출력 다이제스트 동일) · 러너 4.59~5.19초 / 제품 경로 ABBA 3라운드(실모델 · 9컷): 직렬 중앙값 8.52(7.62~11.28) · 병렬 8.07(6.67~11.05)초 — 차 0.45초 < 같은 방식 안 편차 3.6초 · 측정 중 CPU 91% · 다른 testhost 존재(유휴 아님)
## 검증
- Release `-warnaserror` 0W/0E(롤백 후 재빌드) · 전수 xUnit **2779/2779**(38분 46초 · 실 ffmpeg)
## 다음 루프용 1줄 인계
- 병목 1순위 = 깊이 러너 프로세스 기동 + 첫 추론(4.6~5.2초 중 정상 추론 ≈ 0.1초/장) · 36차 판정 = 러너 CUDA 수정 유지(f06b236) / 입력 준비 병렬화 롤백 · VRAM 여백 ≈ 7683 MiB(fp16 피크 468 / 8151)
