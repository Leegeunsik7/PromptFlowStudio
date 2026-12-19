# STATUS (2026-12-19) ⚡ 포토 스토리 8차 — 색 균형 colorbalance → lutrgb 비트 동일 치환 · 1080p cas 대안 실측(미채택)
## 기준
- `master` c8bac58(origin/master·main push 완료) 위 커밋 8106e37 · push 미실행(결과 확인 후 결정)
## 변경
- 🎨 `SceneColorHarmonizer.BuildBalanceShift`: colorbalance(s=m=h=v) = 채널별 `clip(x+round(0.7·v·maxval))`(전체 RGB 큐브 16.7M색 실측 · 채널 간 의존 0) → `lutrgb=r=val+round(k*maxval)…`
- 비트 동일: ±0.100 전 201값 × rgb24 · yuv420p 왕복 + 커브 · 밴딩 제거 문맥 · 컷 출력 PSNR ∞ · 신규 실 ffmpeg 가드(프레임 MD5 44건)
- 미채택: lut3d .cube(17/33 사면체 · 컷 CPU 더 높음 · PSNR 50.7dB 보간 오차) · colorchannelmixer/eq(채널 상수 이동 표현 불가)
- Bench5 `CutFrom/CutTo` 컷 그래프 치환 변형(cas720_25/30 · unsharp5 · casY_usC)
## 실측(8컷 자막 · NVENC · BGM · 5회 중앙값 · c8bac58 워크트리와 2쌍 교차 · 같은 하네스)
| | 첫 렌더 | 캐시 적중 재렌더 | 컷 1개 CPU(단일 스레드) | SSIM | PSNR | 프레임 |
|---|---|---|---|---|---|---|
| 7차 | 12.67s / 13.09s | 4.65s / 3.03s | 5.56 · 6.77 · 6.75s | 0.9701 | 44.70 | 569/569 균일 |
| 8차 | **10.74s / 10.63s** | 3.11s / 3.11s(컷 미실행 · 차이는 부하 잡음) | **3.86 · 3.44 · 4.27s** | 0.9701 | 44.70 | 569/569 균일 |
- 1080p cas 대안(E2E · 3회): cas 720p 0.25 → PSNR 44.49(컷 CPU −0.66s · 윤곽 동등) · 0.30 = 44.51 · unsharp 5×5 = 44.28(사진 윤곽 −5%) · 휘도 cas+색차 unsharp = 44.54 → 전부 44.70 미달 · 종전 유지
## 검증
- Release `-warnaserror` **0W/0E** · 전체 xUnit **2,468/2,468 PASS**(실 ffmpeg · 21분 · 화질 가드 · 569 프레임 포함)
## 미검증
- MAUI 빌드 미실행(BCL 만 사용)
