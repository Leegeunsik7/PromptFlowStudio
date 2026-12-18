# STATUS (2026-12-18) 🎛 원클릭 스타일 프리셋 · 💬 CF급 모션 자막 · 🧠 2.5D 깊이 맵 마스크 인터페이스
## 기준
- `master` 7517773(origin/master·origin/main push 완료) 위 커밋
## 변경
- 🎛 `PhotoStoryStylePresets` 3종(상단 원클릭 · 실행 취소 1단계): 🏢 기업 신뢰형(오빗/패럴랙스 교차·다이내믹/핸드헬드/대기 OFF·미세 그레인 `c0s=3`·릭/블룸/2.5D ON) · 🎬 다이내믹 CF형(7개 ON + 리듬 모션 휩 팬 전환 + 효과음) · 🖼 미니멀 원본형(7개 OFF·색보정만). 영상 카드 모션·카드 길이 불변, 새 필터 없음
- 💬 `KineticCaptions`(프로젝트 기본 ON · 스티처 기본 false): 어절 균형 2줄(3어절 이상 외톨이 줄 금지) + 번인 직전 `.kinetic.ass`(ffmpeg SRT 기본 PlayRes 384×288·동일 스타일 + `\fad(250,0)\move(…+8→…,0,250)`). ASS 실패 → 종전 SRT 번인 폴백, 임시 ASS 삭제. OFF = 종전 인자/문구 동일
- 🧠 `IDepthMaskProvider`(타원 · 사이드카 `*.depth.png` 기본 · ONNX 결선점): 깊이 맵을 캔버스 기하로 배치 → 전경과 같은 zoompan 궤적으로 1/12 저해상도 추적 → `alphamerge`. null/예외 = 타원(문자열 동일). 컷 캐시 키에 깊이 맵 지문 포함
## 검증
- Release `-warnaserror` **0W/0E**
- 신규 `PhotoStoryStyleKineticDepthTests` 21건 PASS(PFS_FFMPEG 실측: 유채색 원본 깊이 마스크 48프레임·U/V 보존·타원과 다른 화면 / 모션 자막 첫 프레임 페이드·30프레임 고정 자막과 동일 안착·색 보존)
- 전체 스위트: 2,403 PASS + 1 FAIL(`OmniChannelPublisherIsolatedTests` 할당 측정 "파서 할당 0" — 무관 모듈, 단독 재실행 3/3 PASS)
## 편차 / 미검증
- ONNX 깊이 모델 미구현(인터페이스만) · 실사진 깊이 맵 미확인(합성 마스크) · MAUI 빌드 미실행
