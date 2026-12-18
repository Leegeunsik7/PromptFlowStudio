# STATUS (2026-12-18) 🛡 포토 스토리 프레임 무결성 · NVENC 화질 보강 · 화질 회귀 가드
## 기준
- `master` 4ad522f(origin/master·origin/main push 완료) 위 커밋
## 변경
- 🧮 프레임 누락 근본 수정: B프레임 TS 세그먼트는 컨테이너 길이가 1프레임 짧게 추정(137프레임 → 5.667초) → concat 이 다음 컷을 당겨 PTS 겹침 → 먹스/CFR 번인에서 유실
  - 렌더 세그먼트 `-bf 0`(`MotionFilterCompiler.SegmentBFrames`) · 직통 복사 세그먼트는 concat 목록에 원본 실측 `duration` 명시(`BuildConcatList(parts, durations)`)
  - 수정 전: 자막 없음 569프레임 중 고유 PTS 567(2개 겹침) · 무손실 컷+자막 568 → 수정 후 6개 조합 전부 569/569 · PTS 균일
- 🎛 NVENC 마스터 CQ 20 → 18(p2 유지 · AQ/lookahead 미사용) — 번인 단독(qp0 기준, 5회 중앙값): p4 cq20 3.13s/SSIM 0.9831/PSNR 46.93 · p2 cq20 2.71s/0.9832/47.15 · **p2 cq18 2.78s/0.9844/47.47** · 자막 띠 SSIM 0.9848(p4 0.9831) · 어두운 그라데이션 PSNR 64.16(p4 63.80)
  - spatial-aq: 자막 띠 SSIM 0.9831로 하락 · temporal-aq+lookahead: +1.1~1.8s → 미채택
- E2E 최종 렌더(8컷 자막 · 3회 중앙값 · 전 단계 무손실 기준본): p4 cq20 10.29s/SSIM 0.9701/PSNR 44.57 · p2 cq20 10.00s/0.9698/44.58 · **p2 cq18 9.94s/0.9706/44.70** · CPU 표준 15.04s/0.9702/43.72
## 신규 가드 `PhotoStoryQualityGuardRealFfmpegTests`(컬러 사진 · 실 ffmpeg · PFS_FFMPEG)
- 자막 유무 × NVENC 유무 × 무손실 컷 6조합: 프레임 수 = 569 · 고유 PTS = 프레임 수 · PTS 간격 균일
- 고속 경로 SSIM ≥ 0.965(전 단계 무손실 기준본) 및 ≥ CPU 표준 기준선 − 0.002 · 프레임 수 일치
- opt-in 벤치 `PFS_QG_BENCH`=라운드(변형별 시간·SSIM·PSNR) · 진단 `PFS_QG_DIAG`
## 검증
- Release `-warnaserror` **0W/0E** · 전체 xUnit 2,431/2,433 → 실패 2건 재실행: CQ 핀(`MapCq(17)`) 갱신 + Pluto 동기화(15초 타이밍 · 변경 무관) → 관련 6클래스 79/79 PASS
## 편차 / 미검증
- SSIM 하한 0.985(요청 예시)는 미채택: 무손실 기준본 대비 모든 손실 경로(CPU 표준 포함)가 ≈0.970(필름 그레인 지배) → 절대 0.965 + 기준선 상대 하한으로 대체
- CQ 18은 납품본 크기 +22%(24초 ≈47MB) · MAUI 빌드 미실행
