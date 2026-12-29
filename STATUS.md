# STATUS (2026-12-30) ✅ 57차 — 💬 r4 스타일·톤 전환 자막 호흡 유지 · 단위 102/102 · eval57 통과
## 기준
- 부모 3e5a432(56차 STATUS 정정) · 코드 fc304a9 · 납품 불변식 유지(24/1 균일 PTS · alimiter 0.75 + 0.95 · TP ≤ −1.0 · |src:model · 2pass-r128 · 정확 키 캐시) · 렌더 인자 무변경
- 근거: eval55 r4(p1 15초 CF → 🏢 기업 신뢰형)는 컷 6 · 자막 6 그대로인데 자막 호흡 규칙이 토글(🎬)만 봐서 경계 5곳 쉼 0.25 → 0.00초
## 변경
- `PhotoStoryComposer.CaptionBreathSecFor`: 🎯 목표 길이(`TargetSeconds` > 0) + 본편 예상 ≤ 20초면 토글 무관 0.25초 · 목표 미지정은 종전(🎬 만) · SRT/ASS 만(덕킹 · 라우드니스 불변)
- `RenderLoadGovernor.CommitReserveBytes` 주석만 56차 실측(합본 겹침 0건 · 외부 커밋 변동 최대 +436 MB)으로 정리 · 값 2,048 MB · 컷 예산 1,152 MB 유지
- `PhotoStoryFiftySeventhPassTests` 6: r4 재현(🎬 → 🏢 → 🖼 쉼 유지 · 목표 0 = 종전) · 목표 미지정 0/−5/NaN · 20초 경계 · 렌더 결선(SRT 쉼 · 덕킹 그래프 바이트 동일)
## 검증
- Release `-warnaserror` 경고 0 · 오류 0(제품 05:42:29~05:43:38 · 테스트 ~05:43:54 · 이후 소스 변경 = STATUS.md 뿐)
- 단위(--no-build · CPU2/스레드2) 45~55 + 57차 102/102(05:44:31~05:44:38 · 57차 6/6 · 56차는 실측 차수라 스위트 없음)
- eval57(05:45:26~05:48:06 · 1/1 통과 2 m 36 s · PFS_EVAL_CUT_LIMIT 미지정): p1/p2/p3 360/336/626 · 24/1 · 균일 PTS · −14.5/−2.1 · −14.0/−2.7 · −14.8/−2.3 · p1/p2/p3 Linear
- 덕킹 7.67 dB · 세로 띠 1.25/1.24/1.24(md5 2ab7d72f… = eval55) · 예측 = 컷 실행 11/11행 · 측정 키 r0–r2 0/4 · r3 4/0 · r4 1/0(= eval55)
- r4 SRT 경계 5곳 전부 0.25초(eval55 0.00) · r4 367프레임 · −14.0/−2.8 불변 · p1/p2/p3 SRT = eval55 · 가드 열 10행 `-` · r1 1행 CPU 86% 8→6컷
- 감시기(-AbortMb 800 · -MaxMinutes 60 · 빌드 전 선기동): 시작 25,382 MB · 최저 18,257 MB(770.13 s) · 중단 0 · 표본 1,696 · 컷 ffmpeg 최고 786 MB(n=30) · 그 외 최고 1,110 MB(motion3)
## 다음
- 3e5a432..HEAD 를 origin/master · origin/main 에 push(이 커밋 포함) · 전수 xUnit 2청크는 이번 차수 미실행(지정 범위만)
- 사전 여백(05:33): RAM 18,491 MB · 커밋 여유 28,863 MB · VRAM 7,098/8,151 MiB · CPU 88/46/42% · testhost/ffmpeg 0개
