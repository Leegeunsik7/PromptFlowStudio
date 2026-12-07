# STATUS (2026-12-07) ⚡ 저사양 렌더 판정 교정 — 오디오 입력 길이 제외 · 터보 선예도 스틸 시퀀스 분리
## 기준
- `master` 00903ca(5초 CPU/NVENC 라우팅 · 터보 업스케일 cas 0.48 · 터보 CLI 사전 진단) 위 교정 커밋 · `origin/master` push
## 변경
- ⏱ `GpuEncodeRunner` 길이 판정: ① 명시적 출력 `-t`(마지막 `-i` 뒤) 최우선 ② 없으면 **비디오/이미지 입력** 길이만 합산. 오디오 전용 입력(`IsAudioOnlyInput` — `.mp3/.wav/.m4a/.aac/.ogg/.flac`)은 프로브·합산 제외, 오디오 입력에 걸린 `-t`(`-t 120 -i bgm.mp3`)도 제외 → 3초 컷 + 2분 BGM 이 123초로 읽혀 NVENC 로 빠지던 오차 해소. 비디오/이미지 입력이 없으면 길이 불명(종전대로 NVENC)
- 🔬 터보 선예도 범위: `FFmpegVideoStitchService.StillSequenceSource`(기본 false) + `BuildMasteringVideoFilter(baseFilter, turboSource, stillSequence)` 추가. `cas=strength=0.48` 은 AI 비디오 터보 컷(≤768×432)의 1080p 업스케일 경로에서만, 포토 스토리 스틸 시퀀스는 해상도·업스케일과 무관하게 `0.35` 고정(`PhotoStoryComposer` 가 클립 마감 체인 · 합본 서비스 양쪽에 스틸 시퀀스임을 명시, 터보 판정 프로브도 생략)
## 검증
- Release `-warnaserror` **0W/0E**
- 전체 xUnit 스위트 병렬 1회(`PFS_FFMPEG` 실 ffmpeg 지정): **2,359/2,359 PASS** · 실패 0 · 건너뜀 0 · 10분 11초
- 신규 회귀 2건(`LowSpecTurboNvencProbeCacheTests`): `Routing_AudioOnlyInputsAreIgnored_ExplicitOutputT_WinsOverInputLengths` · `TurboSharpen_PhotoStoryStillSequence_Keeps035_EvenWhenLowResAndUpscaled`
## 편차 / 미검증
- 오디오 전용 판정은 확장자 기준 — 오디오만 든 `.mp4`/`.mkv` 는 비디오 입력으로 계산됨
- AI 비디오 합본의 터보 판정은 여전히 합본 해상도 기준(설정 토글 아님) — 터보가 아닌 432p 이하 AI 컷도 1080p 업스케일 시 0.48
- 포토 스토리에 섞인 🎬 동영상 카드도 스틸 시퀀스로 취급되어 0.35
- 실 NVENC 재실측 · 앱 UI 육안 확인 · MAUI 빌드 미실행
