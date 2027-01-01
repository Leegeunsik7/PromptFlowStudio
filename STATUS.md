# STATUS (2027-01-02) ✅ 68차 — 스타일 프리셋 적용 내역 분리: 🎬 영상 카드의 휩 팬 전환 추가/정리를 '사진 컷 모션' 수에서 빼고 따로 표기 · 단위 282/282 · eval68 통과
## 기준
- 부모 56c3d28(67차 STATUS) · 코드 4fe43ae · 납품 불변식 유지(24/1 균일 PTS · alimiter 0.75 + 0.95 · TP ≤ −1.0 · |src:model · 2pass-r128 · 정확 키 캐시) · 카드 키 · 길이 · 토글 · 렌더 인자 · 캐시 키 · 마스터링 무변경
- 67차까지: 프리셋 반환 수에 영상 카드 휩 팬 키 변경(65~67차 규칙)이 들어가는데 화면 문구는 모두 '사진 컷 모션 N장 조정' → 사진 컷은 그대로인데 사진 컷이 바뀐 것으로 표기 · 전환(0.3초 + 효과음 · 예상 길이) 증감은 문구에 없음
## 변경
- `PhotoStoryComposer.cs` `PhotoStoryStylePresets.ApplyDetailed` + `PhotoStoryStyleApplyResult(Moved, PhotoMoved, VideoWhipAdded, VideoWhipCleared)`: `Apply` 를 그대로 호출하고 전후 영상 카드 휩 팬 여부만 비교(첫 카드 키 변경 = 사진 컷도 전환도 아님)
- `PhotoStoryViewModel.cs` `ApplyStylePreset`: '사진 컷 모션 N장 조정'(사진 컷만) + '영상 컷 휩 팬 전환 추가 N곳' · '… 정리 N곳' · 사진만 있는 세트 = 67차 문구 그대로 · `FFmpegVideoStitchService.Mastering.cs` 무수정
- `PhotoStorySixtyEighthPassTests` 25: Apply 와 같은 키 · 길이 · 토글 7 · CF 남은 휩 팬(1,0,0,1) · 휩 팬 자리 영상(1,0,1,0) · 첫 카드(1,0,0,0) · 🏢 2곳(2,0,0,2) · 미니멀/사용자 지정 2 · 두 번 적용 3 · 사진만 0~20장 × 3프리셋 · ViewModel 7(문구 · 실행 취소)
- 같은 파일: 무작위 3,000세트 = 전후 키 오라클과 동일(영상 카드 변경 세트 1,502 · 추가 756 · 정리 1,389 · 첫 카드 162 · 사진 컷 17,418) · 영상 전환 증감 = 전환 자리 증감 · 예상 길이 = 전환 증감 × 0.3초
- 실측 문구: `🎬 다이내믹 CF형 스타일 적용 · 사진 컷 모션 5장 조정 · 영상 컷 휩 팬 전환 추가 1곳 · 예상 17.2초` · `🏢 기업 신뢰형 스타일 적용 · 영상 컷 휩 팬 전환 정리 2곳 · 예상 12.5초`
## 검증
- Release `-warnaserror`(build-release.ps1 · UseSharedCompilation=false · 07:41:11~07:42:39): 제품 exit 0 · 0/0 · 테스트 exit 0 · 0/0 · 기존 테스트 기대값 수정 0건
- 단위(run-units.ps1 · --no-build · CPU2/스레드2 · PFS_FFMPEG 지정) 45~55 + 57~68차 282/282(07:43:02~07:43:17 · 클래스 23개 모두 > 0 · 클래스 합 = 282 · 68차 25/25 · 67차 22/22)
- 프리셋 호출 스위트 6개(StyleKineticDepth · FastRender · 32 · 36 · 42 · 44차) 91/91(07:44:11~07:44:22) · 1회차(07:43:25)는 러너 91 통과였으나 로그 파일 Add-Content 공유 위반으로 1줄 유실 → 클래스 합 90 ≠ 91 판정 실패 · 재실행으로 확인
- eval68(07:44:42~07:47:03 · 1/1 통과 2 m 16 s · CUT_LIMIT 미지정 · 깊이 = pass36c 사본 md5 18줄 동일): p1/p2/p3 360/336/626 · 24/1 · 균일 PTS · −14.5/−2.1 · −14.0/−2.7 · −14.8/−2.3 · Linear · deliverable 9/9
- 덕킹 7.67 dB · 세로 띠 기준 md5 2ab7d72f… = eval48 · SRT 11개 = eval67 바이트 동일 · 원장 113줄 · 가린 뒤 eval67 과 다른 줄 4(모두 eval67 쪽 `🧯 부하 가드` 표기 · eval68 0건) · 1필드 변이 검출 · 원본 차이 27줄
- 감시기(-AbortMb 800 · -MaxMinutes 60 · 빌드 전 선기동): 첫 표본 33,199 MB · 전체 최저 24,672 MB(626.68 s · eval 구간) · 중단 0 · 표본 1,213 · 컷 ffmpeg 최고 785 MB(n=31) · 그 외 최고 1,109 MB
## 다음
- 56c3d28..HEAD 를 origin/master · origin/main 에 push(이 커밋 포함) · 전수 xUnit 2청크 · 40 · 41차 RealFfmpeg 클래스 · Mobile 빌드는 이번 차수 미실행
- 사전 여백(07:36:01): 가용 RAM 26,002 MB · 커밋 여유 30,738 MB · VRAM 0/8,151 MiB · CPU 42/62/33% · dotnet/testhost/ffmpeg 0개 · claude 7개(타 세션 무종료)
