# STATUS (2026-12-24) 📸 포토 스토리 35차 — 로컬 깊이 모델 우선 · 휴리스틱 폴백 · 모델 칸 3레이어 · 속도 후보 미채택
## 기준
- 33~34차 a89a709 · 79f948f · 56f2be2 push 완료(master = origin/master = origin/main = 56f2be2) · 35차 bad8185 = 코드 · 스크립트 · 테스트 · **push 안 함**
## 깊이 모델 연동(`LocalDepthModel.cs` · `scripts/depth_anything_v2.py` · `make_depth_maps.ps1`)
- 조회 순서: 사진 옆 사이드카 → 캐시 모델 칸(`depth_….model.depth.png` + `.model.json`) → 휴리스틱 칸(`depth_….depth.png`) → 타원. 두 칸은 서로 덮어쓰지 않음
- 켜는 조건: `PFS_DEPTH_PYTHON` · `PFS_DEPTH_SCRIPT` · `PFS_DEPTH_MODEL` 셋 다 존재(스크립트 `-Python` `-Model` · 선택 `-ModelId` `-Device` `-NoFp16`) · 앱 렌더 경로는 모델을 부르지 않음
- 출처 반영: 모델 칸 컷 캐시 키에 `|src:model` · 메타 `modelTag`(ID · 파일 크기 · 수정 시각 · fp16) 불일치 = 모델 칸 재생성 → 그 컷 키만 변경. 휴리스틱 · 사이드카 키는 종전 그대로
- 스크립트 실측 5종: 모델 성공 2/2(2.26초) · 같은 모델 재실행 건너뜀 2 · 모델 ID 교체 재생성 2 · 깨진 모델 → 휴리스틱 2(1.34초) · 미설정 → 휴리스틱 2
- **한계: 이 PC 에 Depth Anything 모델 없음 · onnxruntime CPU 전용** — 위 실측은 배관 검증용 124바이트 ONNX(밝기 평균). 실모델 · CUDA · FP16 · 화질 미검증 · V2 Small = Apache-2.0, Base/Large = CC-BY-NC-4.0
## 엔진(`MotionFilterCompiler.cs` · `PhotoStoryComposer.cs`)
- 모델 칸 깊이 맵만 전경 · 중경 · 배경 3레이어(중경 +0.015 · 전경 +0.03 · 구간 마스크 38~89 / 115~166 · 레이어별 궤적 추적). 실 이미지 1장 프레임 비교에서 2레이어보다 이중 윤곽 감소(휴리스틱 맵을 모델 칸 이름으로 빌린 측정)
- 타원 · 2레이어 깊이 컷 그래프 = 34차와 문자열까지 동일(덤프 비교 일치) → 기존 컷 캐시 유지 · 광원 스윕은 그래프 안 실측으로 바닥값 0 확인, 식 변경 없음
- 속도 후보 **미채택**(배경 1/2 해상도 + 스윕 회색조): 제품 인자 6회 교차 CPU +8.9% · +5.1%(합성 사진 · 인코딩 포함) / +4.8% · −1.3%(실 이미지 · 필터만). 출력이 비트 단위로 같은 대조쌍이 −5.5% · +23.7% → 잡음이 효과보다 큼
- 3레이어 비용: 2레이어 대비 CPU +39.8%(실 이미지 · 필터만) · +11.8%(합성 · 인코딩 포함) — 같은 잡음 조건
## 검증
- Release `-warnaserror` 0W/0E · 35차 테스트 20/20(`MaxCpuCount=2` · `MaxParallelThreads=2` · 실 ffmpeg)
- 전수 xUnit **100% 미달**: 1차 2774/2779(31분 52초) · 2차 2777/2779(37분 10초). 실패는 타임아웃 · HTTP 취소 계열, 단독 재실행 5/5 · 2/2 통과(1차의 35차 테스트 1건은 시간 상한 단언 수정)
- 2회 모두 실패 `ServiceLifecycleTests.InteractiveReactionEngine_ReconnectThenDisconnect…` · 2차만 `LocalVlmHttpClientTests.Timeout_ReturnsNull…` — 손대지 않은 코드, 원인은 다른 세션 부하로 추정(미확정)
## 다음
- Depth Anything V2 Small ONNX + onnxruntime-gpu 전용 venv 설치 후 실모델 화질 · VRAM · 3레이어 구간 값 검증 · 유휴 PC 에서 전수 재실행과 속도 A/B 재측정
