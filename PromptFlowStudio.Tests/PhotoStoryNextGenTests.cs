using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 차세대 4대 과제 회귀 잠금 —
///   ① 🥁 Pure BCL 비트 감지 + 컷 경계 박자 스냅(BGM 없음·무음 폴백)
///   ② 🎯 피사체 중심 분석 → 줌·패닝·크롭 식 결선(안전 여백)
///   ③ ↩ 30단계 Undo/Redo(불변 스냅샷) + ⚡ 854x480 초고속 프리뷰 프로파일
///   ④ 🎬 AI 동영상(mp4) + 스틸 하이브리드 타임라인
/// 끝의 RealFfmpeg_* 는 실제 ffmpeg 로 실측(없으면 생략).
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]   // 실 ffmpeg 다중 프로세스 실측 4건 — 병렬 풀의 벽시계 단언 테스트를 밀어내지 않도록 단독 실행
public sealed class PhotoStoryNextGenTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_ng_" + Guid.NewGuid().ToString("N"));

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryNextGenTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Media(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "media");
        return p;
    }

    private List<PhotoStoryCard> Cards(int n)
    {
        var list = new List<PhotoStoryCard>(n);
        for (var i = 0; i < n; i++) list.Add(new PhotoStoryCard { ImagePath = Media("p" + i.ToString("00", Inv) + ".jpg") });
        return list;
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static FfmpegRunner Recorder(List<string[]> calls) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner, int w, int h, FFmpegVideoStitchService.FfmpegLoudnessProber? loudness = null, List<string>? cutProbes = null)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, (_, path, _) =>
        {
            if (cutProbes is not null && Path.GetFileName(path).StartsWith("photo_", StringComparison.Ordinal)) lock (cutProbes) cutProbes.Add("probe");
            return Task.FromResult<StitchProbe?>(new StitchProbe(w, h, HasAudio: false, Fps: 24));
        })
        {
            StreamSpecProber = (_, path, _) =>
            {
                if (cutProbes is not null) lock (cutProbes) cutProbes.Add("spec");
                return Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0));
            },
            DurationProber = (_, path, _) =>
            {
                if (cutProbes is not null && Path.GetFileName(path).StartsWith("photo_", StringComparison.Ordinal)) lock (cutProbes) cutProbes.Add("duration");
                return Task.FromResult<double?>(null);
            },
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null, LoudnessProber = loudness,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    // ───────────── 1. 🥁 비트 감지 ─────────────

    /// <summary>클릭 트랙 합성 — <paramref name="periodSec"/> 마다 1kHz 감쇠 버스트(30ms) + 약한 220Hz 바닥음.</summary>
    private static short[] ClickTrack(double seconds, double periodSec, double firstSec, int rate = AudioBeatDetector.SampleRate)
    {
        var pcm = new short[(int)(seconds * rate)];
        for (var i = 0; i < pcm.Length; i++)
        {
            var t = i / (double)rate;
            var v = 0.02 * Math.Sin(2 * Math.PI * 220 * t);
            var since = t - firstSec;
            if (since >= 0)
            {
                var phase = since - Math.Floor(since / periodSec) * periodSec;
                if (phase < 0.03) v += 0.8 * Math.Exp(-phase / 0.008) * Math.Sin(2 * Math.PI * 1000 * phase);
            }
            pcm[i] = (short)Math.Round(Math.Clamp(v, -1, 1) * 32767);
        }
        return pcm;
    }

    private static double GridError(double t, double period, double first)
    {
        var k = Math.Round((t - first) / period);
        return Math.Abs(t - (first + k * period));
    }

    [Theory]
    [InlineData(0.5, 0.25, 120)]     // 120 BPM
    [InlineData(0.6, 0.10, 100)]     // 100 BPM
    [InlineData(0.4, 0.30, 150)]     // 150 BPM
    public void Detect_ClickTrack_FindsBeatsOnTheRealGrid_AndEstimatesTempo(double period, double first, double bpm)
    {
        var a = AudioBeatDetector.Detect(ClickTrack(20, period, first));

        Assert.True(a.HasBeats);
        Assert.InRange(a.Bpm, bpm - 3, bpm + 3);
        Assert.Equal(20, a.DurationSec, 2);
        Assert.InRange(a.Beats.Length, (int)(20 / period) - 4, (int)(20 / period) + 2);
        Assert.All(a.Beats, t => Assert.True(GridError(t, period, first) <= 0.03, "비트 " + t.ToString("0.000", Inv) + "초가 실제 박자에서 벗어남"));
        for (var i = 1; i < a.Beats.Length; i++) Assert.True(a.Beats[i] > a.Beats[i - 1]);       // 오름차순
        Assert.True(a.Onsets.Length >= a.Beats.Length - 2);
    }

    [Fact]
    public void Detect_SilenceSteadyToneAndTooShortInput_HaveNoUsableBeats()
    {
        Assert.False(AudioBeatDetector.Detect(new short[AudioBeatDetector.SampleRate * 10]).HasBeats);            // 무음
        var faint = new short[AudioBeatDetector.SampleRate * 10];
        for (var i = 0; i < faint.Length; i++) faint[i] = (short)(i % 2 == 0 ? 20 : -20);                         // −60 dBFS 이하 잡음
        Assert.False(AudioBeatDetector.Detect(faint).HasBeats);
        var tone = new short[AudioBeatDetector.SampleRate * 10];
        for (var i = 0; i < tone.Length; i++) tone[i] = (short)(12000 * Math.Sin(2 * Math.PI * 440 * i / AudioBeatDetector.SampleRate));
        Assert.False(AudioBeatDetector.Detect(tone).HasBeats);                                                     // 변화 없는 지속음 = 박자 없음
        Assert.Same(BeatAnalysis.Empty, AudioBeatDetector.Detect(new short[100]));
        Assert.Same(BeatAnalysis.Empty, AudioBeatDetector.Detect(ClickTrack(5, 0.5, 0), sampleRate: 1000));       // 표본화율 이상치
    }

    [Fact]
    public async Task Detect_BuiltInBgmPresets_PulsePresetYieldsItsRealTempo_AndEveryPresetIsHandledWithoutFfmpeg()
    {
        // 내장 프리셋을 C# 합성 폴백으로 만든 뒤(ffmpeg 없음) WAV(44.1kHz · 16bit · 스테레오) → 모노 PCM 으로 직접 분석
        var lib = new BuiltInBgmLibraryService(Path.Combine(_dir, "presets"), () => null, null);
        foreach (var preset in BuiltInBgmLibraryService.Presets)
        {
            var wav = await lib.EnsurePresetAsync(preset.Id);
            Assert.NotNull(wav);
            var bytes = await File.ReadAllBytesAsync(wav!);
            var frames = (bytes.Length - BuiltInBgmLibraryService.WavHeaderBytes) / 4;
            var mono = new short[frames];
            for (var i = 0; i < frames; i++)
            {
                var at = BuiltInBgmLibraryService.WavHeaderBytes + i * 4;
                mono[i] = (short)((BitConverter.ToInt16(bytes, at) + BitConverter.ToInt16(bytes, at + 2)) / 2);
            }

            var a = AudioBeatDetector.Detect(mono, BuiltInBgmLibraryService.SampleRate);

            _output.WriteLine(preset.Id + " beats=" + a.Beats.Length.ToString(Inv) + " bpm=" + a.Bpm.ToString("0.0", Inv) + " onsets=" + a.Onsets.Length.ToString(Inv));
            Assert.Equal(BuiltInBgmLibraryService.DurationSec, a.DurationSec, 1);
            for (var i = 1; i < a.Beats.Length; i++) Assert.True(a.Beats[i] > a.Beats[i - 1]);
            Assert.All(a.Beats, t => Assert.InRange(t, 0, a.DurationSec));
            // 비트가 잡히든(스냅) 안 잡히든(고정 리듬 폴백) 계획은 항상 유효한 길이를 낸다
            var plan = PhotoStoryComposer.ArrangeRhythm(20);
            var durs = PhotoStoryComposer.SnapRhythmToBeats(plan, a)?.Plan.DurationsSec ?? plan.DurationsSec;
            Assert.All(durs, d => Assert.InRange(d, PhotoStoryComposer.MinCutSec, PhotoStoryComposer.MaxCutSec));
        }
    }

    [Fact]
    public void ExtendLooped_RepeatsBeatsByAudioLength_AndPcmExtractArgsAreMono16k()
    {
        var a = new BeatAnalysis([0.5, 1.5, 2.5, 3.5], [], 60, 4.0);
        Assert.Equal(new[] { 0.5, 1.5, 2.5, 3.5, 4.5, 5.5, 6.5, 7.5, 8.5 }, AudioBeatDetector.ExtendLooped(a, 9.0));
        Assert.Same(a.Beats, AudioBeatDetector.ExtendLooped(a, 3.0));                                              // 음원이 더 길면 그대로

        var args = AudioBeatDetector.BuildPcmExtractArgs("bgm.mp3", "o.pcm");
        Assert.Equal("1", args[Array.IndexOf(args, "-ac") + 1]);
        Assert.Equal("16000", args[Array.IndexOf(args, "-ar") + 1]);
        Assert.Equal("s16le", args[Array.IndexOf(args, "-f") + 1]);
        Assert.Contains("-vn", args);
        Assert.Equal("o.pcm", args[^1]);
    }

    // ───────────── 2. 🥁 박자 스냅 ─────────────

    private static double[] Grid(double period, double until, double first = 0)
    {
        var list = new List<double>();
        for (var t = first; t <= until; t += period) list.Add(Math.Round(t, 6));
        return list.ToArray();
    }

    /// <summary>테스트 쪽 독립 계산 — 카드 길이(프레임 정렬) → 화면상 컷 경계(휩 팬 겹침 0.30초 · 경계 = 겹침 한가운데).</summary>
    private static double[] Boundaries(IReadOnlyList<double> durs, IReadOnlyCollection<int> whips)
    {
        var b = new double[durs.Count];
        double sum = 0;
        var passed = 0;
        for (var k = 0; k < durs.Count; k++)
        {
            sum += Math.Round(durs[k] * 24) / 24.0;
            if (whips.Contains(k)) passed++;
            b[k] = sum - 0.30 * passed - (whips.Contains(k + 1) ? 0.15 : 0);
        }
        return b;
    }

    [Theory]
    [InlineData(0.5, 0.0)]
    [InlineData(0.6, 0.2)]
    [InlineData(0.4615, 0.1)]        // 130 BPM
    public void SnapDurationsToBeats_PutsEveryCutBoundaryOnABeat_WithinRange_IncludingWhipOverlaps(double period, double first)
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(20);
        var beats = Grid(period, 120, first);

        var snap = PhotoStoryComposer.SnapDurationsToBeats(plan.DurationsSec, plan.WhipCutIndices, beats);

        Assert.Equal(20, snap.Snapped);
        Assert.All(snap.DurationsSec, d => Assert.InRange(d, 1.5, 4.5));
        var independent = Boundaries(snap.DurationsSec, plan.WhipCutIndices);
        for (var k = 0; k < 20; k++)
        {
            Assert.Equal(independent[k], snap.BoundariesSec[k], 6);
            // 프레임(1/24초) 정렬 오차 = 최대 반 프레임
            Assert.True(GridError(snap.BoundariesSec[k], period, first) <= 0.5 / 24 + 1e-6,
                (k + 1).ToString(Inv) + "번 컷 경계 " + snap.BoundariesSec[k].ToString("0.000", Inv) + "초가 비트에서 벗어남");
            Assert.Equal(Math.Round(snap.DurationsSec[k] * 24), snap.DurationsSec[k] * 24, 0);
            // 계획 길이에서 가장 가까운 비트를 골랐다 = 계획 대비 한 박자 이내
            Assert.True(Math.Abs(snap.DurationsSec[k] - plan.DurationsSec[k]) <= period + 0.05);
        }
        // 값 정리(0.01초)를 거쳐도 프레임 수가 보존된다
        Assert.All(snap.DurationsSec, d => Assert.Equal(d, PhotoStoryComposer.ClampDuration(d)));
    }

    [Fact]
    public void SnapDurationsToBeats_NoBeatsOrNoBeatInRange_KeepsPlannedLengths()
    {
        var planned = new[] { 3.0, 2.5, 2.0, 3.5 };
        var none = PhotoStoryComposer.SnapDurationsToBeats(planned, new[] { 2 }, Array.Empty<double>());
        Assert.Equal(0, none.Snapped);
        Assert.Equal(planned, none.DurationsSec);
        Assert.Equal(planned, PhotoStoryComposer.SnapDurationsToBeats(planned, null, null).DurationsSec);

        var far = PhotoStoryComposer.SnapDurationsToBeats(planned, null, new[] { 500.0 });                          // 범위 안에 비트 없음
        Assert.Equal(0, far.Snapped);
        Assert.Equal(planned, far.DurationsSec);

        // 느린 박자(2.4초 간격) — 1.5~4.5초 안에서 고를 수 있는 비트에만 맞춘다
        var slow = PhotoStoryComposer.SnapDurationsToBeats(planned, null, Grid(2.4, 60));
        Assert.Equal(4, slow.Snapped);
        Assert.All(slow.BoundariesSec, b => Assert.True(GridError(b, 2.4, 0) <= 0.5 / 24 + 1e-6));
        Assert.All(slow.DurationsSec, d => Assert.InRange(d, 1.5, 4.5));
    }

    [Fact]
    public void SnapRhythmToBeats_FallsBackToFixedRhythm_WhenBgmHasNoBeats_AndLoopsShortBgm()
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(12);
        Assert.Null(PhotoStoryComposer.SnapRhythmToBeats(plan, null));                                             // BGM 없음
        Assert.Null(PhotoStoryComposer.SnapRhythmToBeats(plan, BeatAnalysis.Empty));                               // 무음
        Assert.Null(PhotoStoryComposer.SnapRhythmToBeats(plan, new BeatAnalysis([1.0, 2.0], [], 0, 10)));           // 비트 부족

        // 8초짜리 BGM(0.5초 박자) — 타임라인은 30초가 넘으므로 반복 재생 주기로 비트를 이어 붙인다
        var snapped = PhotoStoryComposer.SnapRhythmToBeats(plan, new BeatAnalysis(Grid(0.5, 7.9), [], 120, 8.0));
        Assert.NotNull(snapped);
        Assert.Equal(12, snapped!.Value.Snap.Snapped);
        Assert.Equal(plan.MotionKeys, snapped.Value.Plan.MotionKeys);                                              // 모션 배치는 그대로
        Assert.True(snapped.Value.Snap.BoundariesSec[^1] > 25);
        Assert.All(snapped.Value.Snap.BoundariesSec, b => Assert.True(GridError(b, 0.5, 0) <= 0.5 / 24 + 1e-6));
    }

    // ───────────── 3. 🎯 피사체 중심 ─────────────

    /// <summary>평탄한 배경 위에 체커 무늬 패치(얼굴·로고 대역) 1개.</summary>
    private static byte[] Subject(int w, int h, double cx, double cy, int size, byte background = 40)
    {
        var px = new byte[w * h];
        Array.Fill(px, background);
        int x0 = (int)(cx * w) - size / 2, y0 = (int)(cy * h) - size / 2;
        for (var y = Math.Max(0, y0); y < Math.Min(h, y0 + size); y++)
            for (var x = Math.Max(0, x0); x < Math.Min(w, x0 + size); x++)
                px[y * w + x] = (byte)((((x - x0) / 4) + ((y - y0) / 4)) % 2 == 0 ? 235 : 90);
        return px;
    }

    [Theory]
    [InlineData(0.80, 0.30)]
    [InlineData(0.20, 0.70)]
    [InlineData(0.50, 0.15)]
    [InlineData(0.50, 0.50)]
    public void Analyze_FindsOffCenterSubject_AsRatioCoordinates(double cx, double cy)
    {
        var f = ImageFocalPointAnalyzer.Analyze(Subject(128, 72, cx, cy, 20), 128, 72);

        Assert.InRange(f.X, cx - 0.05, cx + 0.05);
        Assert.InRange(f.Y, cy - 0.07, cy + 0.07);
        Assert.InRange(f.X, 0.0, 1.0);
        Assert.InRange(f.Y, 0.0, 1.0);
        Assert.True(f.Confidence >= ImageFocalPointAnalyzer.MinConfidence);
        Assert.Equal(128 / 72.0, f.Aspect, 6);
    }

    [Fact]
    public void Analyze_FlatOrInvalidImages_FallBackToCenter_AndRawFrameLengthIsValidated()
    {
        var flat = new byte[128 * 72];
        Array.Fill(flat, (byte)128);
        var f = ImageFocalPointAnalyzer.Analyze(flat, 128, 72);
        Assert.True(f.IsCenter);
        Assert.Equal(0, f.Confidence);
        Assert.True(ImageFocalPointAnalyzer.Analyze(new byte[10], 128, 72).IsCenter);                              // 버퍼 부족
        Assert.True(ImageFocalPointAnalyzer.Analyze(flat, 4, 4).IsCenter);

        // 두 피사체가 양끝에 있으면 '그 사이 빈 곳'이 아니라 더 밀도 높은 쪽을 고른다
        var two = Subject(128, 72, 0.15, 0.5, 14);
        var big = Subject(128, 72, 0.82, 0.5, 26);
        for (var i = 0; i < two.Length; i++) if (big[i] != 40) two[i] = big[i];
        Assert.InRange(ImageFocalPointAnalyzer.Analyze(two, 128, 72).X, 0.72, 0.92);

        Assert.Null(ImageFocalPointAnalyzer.FromRawFrame(null));
        Assert.Null(ImageFocalPointAnalyzer.FromRawFrame(new byte[3]));                                            // 가짜 실행기가 쓴 3바이트
        Assert.Null(ImageFocalPointAnalyzer.FromRawFrame(new byte[128 * 72 + 5]));                                 // 폭의 배수 아님
        Assert.NotNull(ImageFocalPointAnalyzer.FromRawFrame(Subject(128, 72, 0.8, 0.3, 20)));

        var args = ImageFocalPointAnalyzer.BuildGrayExtractArgs("a.jpg", "o.gray");
        Assert.Equal("scale=128:-2:flags=area,format=gray", args[Array.IndexOf(args, "-vf") + 1]);
        Assert.Equal("rawvideo", args[Array.IndexOf(args, "-f") + 1]);
    }

    [Fact]
    public void MapToCanvas_MovesPhotoCoordinatesOntoFitOrFillCanvas_AndClampsToSafeMargin()
    {
        const double m = ImageFocalPointAnalyzer.SafeMargin;
        // 세로 사진(9:16) → 가로 캔버스(16:9). 맞춤: 사진은 가운데 좁은 띠 → x 가 가운데로 모인다
        var portrait = new SubjectFocalPoint(0.9, 0.3, 9 / 16.0, 0.8);
        var fit = ImageFocalPointAnalyzer.MapToCanvas(portrait, 1920, 1080, fill: false);
        Assert.Equal(0.5 + 0.4 / ((16 / 9.0) / (9 / 16.0)), fit.X, 3);
        Assert.Equal(0.3, fit.Y, 3);

        // 채움: 세로가 넘친다 → 피사체(y=0.3)가 창 한가운데(0.5)로 온다. x 는 그대로(안전 여백 제한)
        var fill = ImageFocalPointAnalyzer.MapToCanvas(portrait, 1920, 1080, fill: true);
        Assert.Equal(0.5, fill.Y, 3);
        Assert.Equal(1 - m, fill.X, 3);

        // 맨 위 가장자리 피사체 — 창이 사진 밖으로 못 나가므로 위쪽에 남고, 고정점은 안전 여백으로 제한
        var top = ImageFocalPointAnalyzer.MapToCanvas(new SubjectFocalPoint(0.5, 0.02, 9 / 16.0, 0.8), 1920, 1080, fill: true);
        Assert.Equal(m, top.Y, 3);
        Assert.Equal(0.0, ImageFocalPointAnalyzer.CoverCropFraction(0.02, 3.16), 6);
        Assert.Equal(1.0, ImageFocalPointAnalyzer.CoverCropFraction(0.99, 3.16), 6);
        Assert.Equal(0.5, ImageFocalPointAnalyzer.CoverCropFraction(0.5, 3.16), 6);
        Assert.Equal(0.5, ImageFocalPointAnalyzer.CoverCropFraction(0.9, 1.0), 6);                                  // 넘치지 않는 축

        // 가로 파노라마(3:1) → 세로 캔버스. 채움은 x 가 중앙으로, 맞춤은 y 가 띠 안으로
        var pano = new SubjectFocalPoint(0.25, 0.8, 3.0, 0.7);
        Assert.Equal(0.5, ImageFocalPointAnalyzer.MapToCanvas(pano, 1080, 1920, fill: true).X, 3);
        Assert.InRange(ImageFocalPointAnalyzer.MapToCanvas(pano, 1080, 1920, fill: false).Y, 0.5, 0.6);

        Assert.Equal((0.5, 0.5), ImageFocalPointAnalyzer.MapToCanvas(SubjectFocalPoint.Center, 1920, 1080, fill: true));   // 비율 불명 = 정중앙
        Assert.Equal((0.5, 0.5), ImageFocalPointAnalyzer.MapToCanvas(new SubjectFocalPoint(double.NaN, 0.5, 1.5, 1), 1920, 1080, false));
    }

    [Fact]
    public void MotionCompiler_TracksFocalPoint_InsteadOfDeadCenter_ForZoomPanAndCrop()
    {
        // 정중앙 = 종전 식과 글자까지 동일
        foreach (var key in new[] { "zoom_in", "zoom_out", "overshoot", "stagger", "orbit", "parallax", "whip_pan" })
            Assert.Equal(MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 3.0), MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 3.0, 0.5, 0.5));
        Assert.Equal(MotionFilterCompiler.Compile("orbit", 1280, 720, 30), MotionFilterCompiler.Compile("orbit", 1280, 720, 30, 0.5, 0.5));
        Assert.Contains("x='(iw-iw/zoom)/2':y='(ih-ih/zoom)/2'", MotionFilterCompiler.CompileStill("zoom_in", 1920, 1080, 24, 3.0));

        // 줌인/줌아웃·오버슈트·스태거 — 고정점 = 피사체
        foreach (var key in new[] { "zoom_in", "zoom_out", "overshoot", "stagger" })
            Assert.Contains("x='(iw-iw/zoom)*0.8':y='(ih-ih/zoom)*0.3'", MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 3.0, 0.8, 0.3));
        // 오빗 — 피사체 중심 · 반경은 가까운 가장자리까지(창이 화면 밖으로 나가지 않음)
        var orbit = MotionFilterCompiler.CompileStill("orbit", 1920, 1080, 24, 3.0, 0.8, 0.3)!;
        Assert.Contains("x='(iw-iw/zoom)*(0.8+0.2*cos(", orbit);
        Assert.Contains("y='(ih-ih/zoom)*(0.3+0.3*sin(", orbit);
        // 패럴랙스 — 가로 슬라이드는 유지, 세로만 피사체 높이
        var parallax = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.8, 0.3)!;
        Assert.Contains("y='(ih-ih/zoom)*0.3'", parallax);
        Assert.DoesNotContain("(iw-iw/zoom)*0.8", parallax);
        // 휩 팬 — 피사체에 안착
        Assert.Contains("x='(iw-iw/zoom)*(0.8+0.2*(1-(", MotionFilterCompiler.CompileStill("whip_pan", 1920, 1080, 24, 3.0, 0.8, 0.3));

        // C# 기준 구현과 1:1 — 창 위치가 항상 0..1(화면 안)
        foreach (var kind in Enum.GetValues<CinematicMotionKind>())
            for (var t = 0.0; t <= 3.0; t += 0.05)
            {
                var s = MotionFilterCompiler.Sample(kind, t, 0.8, 0.3);
                Assert.InRange(s.XFrac, -1e-9, 1 + 1e-9);
                Assert.InRange(s.YFrac, -1e-9, 1 + 1e-9);
                Assert.Equal(MotionFilterCompiler.Sample(kind, t).Zoom, s.Zoom, 9);
                var c = MotionFilterCompiler.Sample(kind, t, 0.5, 0.5);
                Assert.Equal(MotionFilterCompiler.Sample(kind, t).XFrac, c.XFrac, 9);
                Assert.Equal(MotionFilterCompiler.Sample(kind, t).YFrac, c.YFrac, 9);
            }
        var landed = MotionFilterCompiler.Sample(CinematicMotionKind.WhipPan, 2.0, 0.8, 0.3);
        Assert.Equal((0.8, 0.3), (Math.Round(landed.XFrac, 6), Math.Round(landed.YFrac, 6)));

        // 이상치 좌표는 정중앙/범위 내로
        Assert.Equal("(iw-iw/zoom)/2", MotionFilterCompiler.FocalOffsetExpr(true, double.NaN));
        Assert.Equal("(ih-ih/zoom)*1", MotionFilterCompiler.FocalOffsetExpr(false, 7));
        Assert.Equal("crop=1920:1080:x='clip(iw*0.8-ow/2,0,iw-ow)':y='clip(ih*0.3-oh/2,0,ih-oh)'", MotionFilterCompiler.CompileFocalCrop(1920, 1080, 0.8, 0.3));
    }

    [Fact]
    public void BuildStillClipArgs_FocalAndFill_CropAroundSubject_AndZoomTowardMappedCanvasPoint()
    {
        var focal = new SubjectFocalPoint(0.82, 0.19, 9 / 16.0, 0.9);                                                     // 세로 사진 위쪽 얼굴

        // 채움 — 원본 좌표로 크롭 · 줌 고정점은 캔버스 좌표(얼굴이 창 가운데 → y=0.5)
        var fill = Graph(PhotoStoryComposer.BuildStillClipArgs("a.jpg", "zoom_in", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, fill: true, focal)!);
        Assert.StartsWith("[0:v]scale=3840:2160:force_original_aspect_ratio=increase:flags=lanczos:out_range=tv,crop=3840:2160:x='clip(iw*0.82-ow/2,0,iw-ow)':y='clip(ih*0.19-oh/2,0,ih-oh)',setsar=1,zoompan=", fill);
        var (fx, fy) = ImageFocalPointAnalyzer.MapToCanvas(focal, 1920, 1080, fill: true);
        Assert.Equal(0.5, fy, 3);
        Assert.Contains("x='(iw-iw/zoom)*" + fx.ToString("0.#####", Inv) + "':y='(ih-ih/zoom)/2'", fill);
        Assert.DoesNotContain("gblur", fill);                                                                      // 채움은 흐린 배경이 없다

        // 맞춤 — 흐린 배경 유지 · 고정점만 피사체 쪽으로
        var fit = Graph(PhotoStoryComposer.BuildStillClipArgs("a.jpg", "zoom_in", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, fill: false, focal)!);
        var (mx, my) = ImageFocalPointAnalyzer.MapToCanvas(focal, 1920, 1080, fill: false);
        Assert.Contains("gblur=sigma=48", fit);
        Assert.Contains("x='(iw-iw/zoom)*" + mx.ToString("0.#####", Inv) + "':y='(ih-ih/zoom)*" + my.ToString("0.#####", Inv) + "'", fit);
        Assert.InRange(my, ImageFocalPointAnalyzer.SafeMargin, 1 - ImageFocalPointAnalyzer.SafeMargin);

        // 분석 불가(신뢰도 0) = 종전 인자와 완전히 같다
        Assert.Equal(PhotoStoryComposer.BuildStillClipArgs("a.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4"),
                     PhotoStoryComposer.BuildStillClipArgs("a.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center));
    }

    // ───────────── 4. ↩ 30단계 Undo/Redo ─────────────

    [Fact]
    public void History_KeepsThirtyImmutableSnapshots_DropsOldest_AndNewEditClearsRedo()
    {
        Assert.Equal(30, PhotoStoryHistory.MaxSteps);
        var h = new PhotoStoryHistory("s0");
        Assert.False(h.CanUndo);
        Assert.Null(h.Undo());
        Assert.Null(h.Redo());
        Assert.False(h.Commit("s0"));                                                                              // 같은 상태는 단계 소모 없음

        for (var i = 1; i <= 35; i++) Assert.True(h.Commit("s" + i.ToString(Inv)));
        Assert.Equal(30, h.UndoCount);
        Assert.Equal("s35", h.Current);
        for (var i = 34; i >= 5; i--) Assert.Equal("s" + i.ToString(Inv), h.Undo());                               // 30단계 역순 복원
        Assert.Null(h.Undo());                                                                                     // s0~s4 는 밀려났다
        Assert.Equal(30, h.RedoCount);
        Assert.Equal("s6", h.Redo());
        Assert.Equal("s7", h.Redo());
        Assert.True(h.Commit("branch"));
        Assert.False(h.CanRedo);                                                                                   // 새 편집 → 다시 실행 불가
        Assert.Equal("s7", h.Undo());
        Assert.Equal("branch", h.Redo());
        h.Reset("fresh");
        Assert.False(h.CanUndo || h.CanRedo);
        Assert.Equal("fresh", h.Current);
    }

    [Fact]
    public void Snapshot_RoundTripsStateExactly_WithoutSanitizing()
    {
        var p = new PhotoStoryProject { Title = "  끝 공백  ", Vertical = true, FillFrame = true, SubjectFraming = false, BgmId = "local", BgmPath = @"C:\m\a.mp3", BgmVolumePct = 55 };
        p.Cards.Add(new PhotoStoryCard { ImagePath = @"C:\p\a.jpg", DurationSec = 2.04, Caption = "첫 컷", MotionKey = "orbit" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = @"C:\p\b.mp4", DurationSec = 4.5 });
        var snap = PhotoStoryComposer.Snapshot(p);
        Assert.DoesNotContain('\n', snap);
        Assert.DoesNotContain("IsVideo", snap);                                                                    // 계산 속성은 저장 안 함

        var r = PhotoStoryComposer.RestoreSnapshot(snap)!;
        Assert.Equal(snap, PhotoStoryComposer.Snapshot(r));
        Assert.Equal("  끝 공백  ", r.Title);                                                                      // 값 정리 없이 그대로
        Assert.True(r.Cards[1].IsVideo);
        Assert.NotSame(p.Cards[0], r.Cards[0]);
        p.Cards[0].Caption = "변경";                                                                               // 원본을 바꿔도 스냅샷은 불변
        Assert.Equal("첫 컷", PhotoStoryComposer.RestoreSnapshot(snap)!.Cards[0].Caption);
        Assert.Null(PhotoStoryComposer.RestoreSnapshot(null));
        Assert.Null(PhotoStoryComposer.RestoreSnapshot("{bad"));
    }

    private PhotoStoryViewModel Vm(PhotoStoryService service)
        => new(service, new BuiltInBgmLibraryService(Path.Combine(_dir, "bgm"), () => null, null), _ => Task.FromResult<TransitionSfxClip?>(null));

    [Fact]
    public void ViewModel_UndoRedo_RestoresThirtySteps_OfEveryKindOfEdit()
    {
        var calls = new List<string[]>();
        using var vm = Vm(new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls), 1920, 1080)));
        Assert.False(vm.CanUndo);
        Assert.False(vm.Undo());
        Assert.False(vm.Redo());

        var paths = Enumerable.Range(0, 4).Select(i => Media("u" + i.ToString(Inv) + (i == 3 ? ".mp4" : ".jpg"))).ToArray();
        Assert.Equal(4, vm.AddPhotos(paths));                                                                      // 1단계
        Assert.True(vm.Cards[3].IsVideo);
        var afterAdd = PhotoStoryComposer.Snapshot(vm.Project);

        // 서로 다른 편집 35회 → 실행 취소는 30단계까지만
        for (var i = 0; i < 35; i++) vm.SetCaption(0, "c" + i.ToString(Inv));
        Assert.Equal(30, vm.UndoCount);
        for (var i = 33; i >= 4; i--)
        {
            Assert.True(vm.Undo());
            Assert.Equal("c" + i.ToString(Inv), vm.Cards[0].Caption);
        }
        Assert.False(vm.Undo());                                                                                   // 31번째는 없다
        Assert.Equal("c4", vm.Cards[0].Caption);
        Assert.Equal(30, vm.RedoCount);
        for (var i = 5; i <= 34; i++)
        {
            Assert.True(vm.Redo());
            Assert.Equal("c" + i.ToString(Inv), vm.Cards[0].Caption);
        }
        Assert.False(vm.Redo());

        // 종류별 편집 → 한 단계씩 정확히 복원
        var before = PhotoStoryComposer.Snapshot(vm.Project);
        var states = new List<string> { before };
        void Step(Action edit) { edit(); states.Add(PhotoStoryComposer.Snapshot(vm.Project)); }
        Step(() => vm.Move(0, 1));
        Step(() => vm.SetDuration(1, 4.4));
        Step(() => vm.SetMotion(2, "parallax"));
        Step(() => vm.Remove(3));
        Step(() => { vm.Project.Vertical = true; vm.Project.FillFrame = true; vm.NotifyOptionsChanged(); });      // 화면이 직접 바꾸고 알리는 옵션
        Step(() => { vm.Project.Title = "여행"; vm.NotifyOptionsChanged(); });
        Step(() => vm.AutoArrangeRhythm());
        Step(() => vm.Clear());
        Assert.Equal(0, vm.Count);
        Assert.Equal(states.Count, states.Distinct().Count());                                                     // 모두 다른 상태
        for (var i = states.Count - 2; i >= 0; i--)
        {
            Assert.True(vm.Undo());
            Assert.Equal(states[i], PhotoStoryComposer.Snapshot(vm.Project));
        }
        Assert.Equal(4, vm.Count);
        Assert.False(vm.Project.Vertical);
        for (var i = 1; i < states.Count; i++)
        {
            Assert.True(vm.Redo());
            Assert.Equal(states[i], PhotoStoryComposer.Snapshot(vm.Project));
        }

        // 값이 안 바뀐 편집·알림은 단계를 쓰지 않는다
        Assert.True(vm.Undo());
        var count = vm.UndoCount;
        vm.NotifyOptionsChanged();
        vm.SetCaption(0, vm.Cards[0].Caption);
        Assert.Equal(count, vm.UndoCount);
        Assert.True(vm.CanRedo);

        // 실행 취소 뒤 새 편집 → 다시 실행 스택 비움
        vm.SetCaption(0, "새 갈래");
        Assert.False(vm.CanRedo);
        Assert.Contains("↩", RunUndoStatus(vm));
        Assert.NotEqual(afterAdd, PhotoStoryComposer.Snapshot(vm.Project));
        Assert.Empty(calls);                                                                                       // 편집·히스토리는 ffmpeg 를 부르지 않는다
    }

    private static string RunUndoStatus(PhotoStoryViewModel vm)
    {
        Assert.True(vm.Undo());
        return vm.Status;
    }

    [Fact]
    public void ViewModel_LoadIsUndoable_AndRestoredProjectIsANewObject()
    {
        using var vm = Vm(new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), null));
        vm.AddPhotos(new[] { Media("l0.jpg"), Media("l1.jpg") });
        vm.SetCaption(0, "저장본");
        var saved = Path.Combine(_dir, "undo" + PhotoStoryComposer.ProjectExtension);
        Assert.True(vm.Save(saved));
        vm.Remove(1);
        vm.SetCaption(0, "작업 중");
        var working = vm.Project;

        Assert.True(vm.Load(saved));
        Assert.Equal(2, vm.Count);
        Assert.True(vm.Undo());                                                                                    // 불러오기 직전으로
        Assert.Equal((1, "작업 중"), (vm.Count, vm.Cards[0].Caption));
        Assert.NotSame(working, vm.Project);                                                                       // 복원 = 새 객체(스냅샷 불변)
        Assert.True(vm.Redo());
        Assert.Equal((2, "저장본"), (vm.Count, vm.Cards[0].Caption));
    }

    // ───────────── 5. 🥁 뷰모델 — 리듬 자동 배치 + 비트 스냅 ─────────────

    [Fact]
    public async Task ViewModel_AutoArrangeRhythmAsync_SnapsCardsToBgmBeats_AsOneUndoStep_AndFallsBackWithoutBgmOrBeats()
    {
        var calls = new List<string[]>();
        var asked = new List<string>();
        BeatAnalysis? answer = new BeatAnalysis(Grid(0.5, 19.9, 0.25), [], 120, 20.0);
        var service = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls), 1920, 1080))
        {
            BeatAnalyzer = (_, path, _) => { lock (asked) asked.Add(path); return Task.FromResult<BeatAnalysis?>(answer); },
        };
        using var vm = Vm(service);
        vm.AddPhotos(Enumerable.Range(0, 12).Select(i => Media("b" + i.ToString("00", Inv) + ".jpg")).ToArray());
        var fixedPlan = PhotoStoryComposer.ArrangeRhythm(12);

        // ① BGM 미선택 → 기존 고정 리듬 그대로 · 분석 호출 없음
        Assert.True(await vm.AutoArrangeRhythmAsync());
        Assert.Equal(fixedPlan.DurationsSec, vm.Cards.Select(c => c.DurationSec).ToArray());
        Assert.Empty(asked);
        Assert.DoesNotContain("🥁", vm.Status);
        Assert.True(vm.Undo());

        // ② 내 음악 파일 선택 → 실제 비트로 스냅
        var bgm = Media("song.mp3");
        vm.Project.BgmId = BuiltInBgmLibraryService.LocalFileId;
        vm.Project.BgmPath = bgm;
        vm.NotifyOptionsChanged();
        var undoBefore = vm.UndoCount;
        var before = PhotoStoryComposer.Snapshot(vm.Project);

        Assert.True(await vm.AutoArrangeRhythmAsync());

        Assert.Equal(new[] { bgm }, asked);
        Assert.False(vm.IsBusy);
        Assert.Contains("🥁 비트 스냅 12/12컷(120 BPM)", vm.Status);
        Assert.Equal(fixedPlan.MotionKeys, vm.Cards.Select(c => c.MotionKey).ToArray());
        var durs = vm.Cards.Select(c => c.DurationSec).ToArray();
        Assert.NotEqual(fixedPlan.DurationsSec, durs);
        Assert.All(durs, d => Assert.InRange(d, 1.5, 4.5));
        var bounds = Boundaries(durs, PhotoStoryComposer.WhipCutIndices(vm.Cards));
        Assert.All(bounds, b => Assert.True(GridError(b, 0.5, 0.25) <= 0.5 / 24 + 1e-6, "경계 " + b.ToString("0.000", Inv)));
        Assert.Equal(undoBefore + 1, vm.UndoCount);                                                                // 고정 리듬 + 스냅 = 1단계
        Assert.True(vm.Undo());
        Assert.Equal(before, PhotoStoryComposer.Snapshot(vm.Project));
        Assert.True(vm.Redo());
        Assert.Equal(durs, vm.Cards.Select(c => c.DurationSec).ToArray());

        // ③ 무음 BGM(비트 없음) → 고정 리듬 폴백
        answer = BeatAnalysis.Empty;
        Assert.True(await vm.AutoArrangeRhythmAsync());
        Assert.Equal(fixedPlan.DurationsSec, vm.Cards.Select(c => c.DurationSec).ToArray());
        Assert.Contains("비트 미검출 — 고정 리듬 유지", vm.Status);

        // ④ 분석 불가(ffmpeg 추출 실패) · BGM 파일 누락 → 고정 리듬 폴백
        answer = null;
        Assert.True(await vm.AutoArrangeRhythmAsync());
        Assert.Contains("비트 분석 불가 — 고정 리듬 유지", vm.Status);
        vm.Project.BgmPath = Path.Combine(_dir, "gone.mp3");
        var askedBefore = asked.Count;
        Assert.True(await vm.AutoArrangeRhythmAsync());
        Assert.Equal(askedBefore, asked.Count);
        Assert.Contains("고정 리듬 유지", vm.Status);
        Assert.Equal(fixedPlan.DurationsSec, vm.Cards.Select(c => c.DurationSec).ToArray());
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Service_AnalyzeBeats_IsSkippedForInjectedRunnerWithoutAnalyzer_AndIsolatesAnalyzerFailures()
    {
        var calls = new List<string[]>();
        Assert.Null(await new PhotoStoryService(() => "ffmpeg", Recorder(calls), null).AnalyzeBeatsAsync(Media("x.mp3")));   // 주입 실행기 = 분석기 없음
        Assert.Null(await new PhotoStoryService(() => null, null, null).AnalyzeBeatsAsync(Media("y.mp3")));                  // ffmpeg 부재
        Assert.Null(await new PhotoStoryService(() => "ffmpeg", Recorder(calls), null) { BeatAnalyzer = (_, _, _) => throw new InvalidOperationException("boom") }.AnalyzeBeatsAsync(Media("z.mp3")));
        Assert.Null(await new PhotoStoryService(() => "ffmpeg", Recorder(calls), null).AnalyzeBeatsAsync(" "));
        Assert.Empty(calls);
    }

    // ───────────── 6. ⚡ 프리뷰 프로파일 · 🎬 하이브리드 타임라인(인자·흐름) ─────────────

    [Fact]
    public void PreviewProfile_Is854x480UltrafastSinglePass_AndMasterStays1080p()
    {
        var pv = PhotoStoryRenderProfile.Preview;
        Assert.Equal((854, 480), pv.Size(vertical: false));
        Assert.Equal((480, 854), pv.Size(vertical: true));
        Assert.Equal(("ultrafast", 28, 1, true, "_preview.mp4"), (pv.Preset, pv.Crf, pv.Supersample, pv.FastPreview, pv.FileSuffix));
        var ms = PhotoStoryRenderProfile.Master;
        Assert.Equal((1920, 1080), ms.Size(false));
        Assert.Equal(("veryfast", 17, 2, false, "_full.mp4"), (ms.Preset, ms.Crf, ms.Supersample, ms.FastPreview, ms.FileSuffix));

        var args = PhotoStoryComposer.BuildStillClipArgs("a.jpg", "zoom_in", 2.0, 854, 480, true, "o.mp4", pv, fill: false, SubjectFocalPoint.Center)!;
        var g = Graph(args);
        Assert.Contains("scale=854:480:force_original_aspect_ratio=increase", g);                                  // 1배 캔버스(슈퍼샘플 없음)
        Assert.Contains("gblur=sigma=24", g);
        Assert.Contains(":d=48:s=854x480:fps=24", g);
        Assert.DoesNotContain("gradfun", g);                                                                       // 프리뷰는 밴딩 제거·선명화 생략(색보정만)
        Assert.EndsWith(StoryboardStitchService.GradingFilter + ",format=yuv420p[psv]", g);
        Assert.Equal(StoryboardStitchService.GradingFilter, PhotoStoryComposer.BuildFinishChain(true, pv));
        Assert.Null(PhotoStoryComposer.BuildFinishChain(false, pv));
        Assert.Equal(PhotoStoryComposer.BuildFinishChain(true), PhotoStoryComposer.BuildFinishChain(true, ms));
        Assert.EndsWith("setsar=1,format=yuv420p,format=yuv420p[psv]", Graph(PhotoStoryComposer.BuildStillClipArgs("a.jpg", "zoom_in", 2.0, 854, 480, false, "o.mp4", pv, false, SubjectFocalPoint.Center)!));
        Assert.Equal("ultrafast", args[Array.IndexOf(args, "-preset") + 1]);
        Assert.Equal("28", args[Array.IndexOf(args, "-crf") + 1]);
        Assert.Equal("24000", args[Array.IndexOf(args, "-video_track_timescale") + 1]);                            // 표준 규격은 본 렌더와 동일

        var ts = new DateTime(2026, 12, 7, 9, 5, 3);
        Assert.EndsWith("photostory_20261207_090503_preview.mp4", PhotoStoryComposer.BuildOutputPath(@"C:\o", ts, pv));
        Assert.EndsWith("photostory_20261207_090503_full.mp4", PhotoStoryComposer.BuildOutputPath(@"C:\o", ts));

        // 합본 세그먼트도 프리뷰에서는 ultrafast
        var seg = MotionFilterCompiler.BuildStandardSegmentArgs("a.mp4", null, 854, 480, false, "o.ts", fastPreview: true);
        Assert.Equal("ultrafast", seg[Array.IndexOf(seg, "-preset") + 1]);
        var std = MotionFilterCompiler.BuildStandardSegmentArgs("a.mp4", null, 854, 480, false, "o.ts");
        Assert.Equal("veryfast", std[Array.IndexOf(std, "-preset") + 1]);
    }

    [Fact]
    public void VideoCards_AreAcceptedBesideStills_AndNormalizedToTheSameStandardClip()
    {
        Assert.True(PhotoStoryComposer.IsSupportedVideo(@"C:\wan\clip.MP4"));
        Assert.False(PhotoStoryComposer.IsSupportedVideo("a.mov"));
        Assert.False(PhotoStoryComposer.IsSupportedImage("a.mp4"));
        Assert.True(PhotoStoryComposer.IsSupportedMedia("a.mp4") && PhotoStoryComposer.IsSupportedMedia("a.webp"));
        Assert.Contains("*.mp4", PhotoStoryComposer.PickerFilter);

        var cards = new List<PhotoStoryCard>();
        Assert.Equal((3, 0, 1), PhotoStoryComposer.AddPhotos(cards, new[] { Media("s0.jpg"), Media("wan.mp4"), Media("doc.gif"), Media("s1.png") }));
        Assert.Equal(new[] { false, true, false }, cards.Select(c => c.IsVideo).ToArray());
        Assert.Null(PhotoStoryComposer.Validate(cards));

        var args = PhotoStoryComposer.BuildVideoClipArgs(@"C:\wan\clip.mp4", 3.0, 1920, 1080, cinematicGrade: true, @"C:\o\photo_01.mp4", PhotoStoryRenderProfile.Master, fill: false);
        var g = Graph(args);
        Assert.StartsWith("[0:v]fps=24,setpts=PTS-STARTPTS,split=2[psb][psf];", g);                                // 프레임률 정규화 먼저
        Assert.Contains("scale=1920:1080:force_original_aspect_ratio=decrease:flags=lanczos:out_range=tv", g);     // 영상은 1배 캔버스(슈퍼샘플 불필요)
        Assert.Contains(",tpad=stop_mode=clone:stop_duration=3,", g);                                              // 짧은 영상은 마지막 프레임 유지
        Assert.Contains(StoryboardStitchService.GradingFilter, g);                                                 // 스틸과 같은 색보정·마감
        Assert.EndsWith(",gradfun=strength=1.2:radius=8,cas=strength=0.35,format=yuv420p[psv]", g);
        Assert.DoesNotContain("zoompan", g);
        Assert.Equal("72", args[Array.IndexOf(args, "-frames:v") + 1]);                                            // 카드 길이 = 정확한 프레임 수
        Assert.Contains("-an", args);                                                                              // 원본 음성 제외
        foreach (var (flag, value) in new[] { ("-preset", "veryfast"), ("-crf", "17"), ("-pix_fmt", "yuv420p"), ("-r", "24"), ("-video_track_timescale", "24000") })
            Assert.Equal(value, args[Array.IndexOf(args, flag) + 1]);

        var fill = Graph(PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 2.0, 1080, 1920, false, "o.mp4", PhotoStoryRenderProfile.Preview, fill: true));
        Assert.StartsWith("[0:v]fps=24,setpts=PTS-STARTPTS,scale=1080:1920:force_original_aspect_ratio=increase", fill);
        Assert.Contains("crop=1080:1920:x='clip(iw*0.5-ow/2,0,iw-ow)'", fill);
    }

    [Fact]
    public void LowResAiVideoCard_UsesTurboSharpen048_StillsAndHighResVideoKeep035()
    {
        var video = new PhotoStoryCard { ImagePath = @"C:\wan\turbo.mp4" };
        var mov = new PhotoStoryCard { ImagePath = @"C:\wan\turbo.mov" };
        var still = new PhotoStoryCard { ImagePath = @"C:\p\tiny.jpg" };
        Assert.True(PhotoStoryComposer.IsLowResAiVideoCard(video, 768, 432));
        Assert.True(PhotoStoryComposer.IsLowResAiVideoCard(video, 736, 416));                    // 추론 격자
        Assert.True(PhotoStoryComposer.IsLowResAiVideoCard(video, 432, 768));                    // 세로형
        Assert.Equal(mov.IsVideo, PhotoStoryComposer.IsLowResAiVideoCard(mov, 768, 432));        // IsVideo 기반 — 카드가 받는 영상 확장자(현재 mp4)가 늘면 자동 적용
        Assert.False(PhotoStoryComposer.IsLowResAiVideoCard(video, 1280, 720));                  // 고해상도 영상 = 0.35
        Assert.False(PhotoStoryComposer.IsLowResAiVideoCard(video, 0, 0));                       // 해상도 불명 = 0.35
        Assert.False(PhotoStoryComposer.IsLowResAiVideoCard(still, 640, 360));                   // 🖼 스틸 사진은 해상도 무관 0.35

        var lo = Graph(PhotoStoryComposer.BuildVideoClipArgs("lo.mp4", 3.0, 1920, 1080, cinematicGrade: true, "o.mp4", PhotoStoryRenderProfile.Master, fill: false, toneFilter: null, lowResAiVideo: true));
        Assert.EndsWith("," + StoryboardStitchService.GradingFilter + ",gradfun=strength=1.2:radius=8,cas=strength=0.48,format=yuv420p[psv]", lo);
        Assert.DoesNotContain("cas=strength=0.35", lo);
        var loNoGrade = Graph(PhotoStoryComposer.BuildVideoClipArgs("lo.mp4", 3.0, 1920, 1080, false, "o.mp4", PhotoStoryRenderProfile.Master, false, null, lowResAiVideo: true));
        Assert.EndsWith(",tpad=stop_mode=clone:stop_duration=3,gradfun=strength=1.2:radius=8,cas=strength=0.48,format=yuv420p[psv]", loNoGrade);
        var hi = Graph(PhotoStoryComposer.BuildVideoClipArgs("hi.mp4", 3.0, 1920, 1080, false, "o.mp4", PhotoStoryRenderProfile.Master, false, null, lowResAiVideo: false));
        Assert.EndsWith(",cas=strength=0.35,format=yuv420p[psv]", hi);
        var pv = Graph(PhotoStoryComposer.BuildVideoClipArgs("lo.mp4", 3.0, 854, 480, false, "o.mp4", PhotoStoryRenderProfile.Preview, false, null, lowResAiVideo: true));
        Assert.DoesNotContain("cas=", pv);                                                        // ⚡ 프리뷰는 종전대로 선명화 생략
        Assert.Equal(PhotoStoryComposer.BuildFinishChain(true), PhotoStoryComposer.BuildFinishChain(true, PhotoStoryRenderProfile.Master, lowResAiVideo: false));
    }

    [Fact]
    public async Task Render_LowResAiVideoCard_GetsCas048_HighResVideoAndStillsKeep035()
    {
        var project = new PhotoStoryProject { Title = "선예도", BrandOutro = false, TransitionSfx = false, SubjectFraming = false };
        project.Cards.AddRange(Cards(4));
        project.Cards[1].ImagePath = Media("ai_turbo.mp4");
        project.Cards[2].ImagePath = Media("ai_full.mp4");
        var probed = new List<string>();
        Func<string, string, CancellationToken, Task<StitchProbe?>> prober = (_, media, _) =>
        {
            var name = Path.GetFileName(media);
            lock (probed) probed.Add(name);
            return Task.FromResult<StitchProbe?>(name.StartsWith("ai_turbo", StringComparison.Ordinal) ? new StitchProbe(768, 432, false, 16) : new StitchProbe(1920, 1080, false, 24));
        };
        var calls = new List<string[]>();
        FFmpegVideoStitchService.FfmpegLoudnessProber loud = (_, _, _) => Task.FromResult<FFmpegVideoStitchService.LoudnessMeasurement?>(new(-20, -3, 5, -30, 0.2));
        var r = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls), 1920, 1080, loud, new List<string>())) { VideoSourceProber = prober }
            .RenderAsync(project, Path.Combine(_dir, "cas", "cas_full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(new[] { "ai_full.mp4", "ai_turbo.mp4" }, probed.OrderBy(x => x, StringComparer.Ordinal).ToArray());   // 영상 카드만 실측(스틸 제외)
        var clips = calls.Where(IsClip).OrderBy(a => a[^1], StringComparer.Ordinal).ToList();
        Assert.Equal(4, clips.Count);
        Assert.Contains("cas=strength=0.48", Graph(clips[1]));                                   // 🎬 ≤768×432 AI 영상 카드
        Assert.DoesNotContain("cas=strength=0.35", Graph(clips[1]));
        Assert.Contains("cas=strength=0.35", Graph(clips[2]));                                   // 1080p 영상 카드
        Assert.Contains("cas=strength=0.35", Graph(clips[0]));                                   // 🖼 스틸
        Assert.Contains("cas=strength=0.35", Graph(clips[3]));
        Assert.DoesNotContain("cas=strength=0.48", Graph(clips[0]));
    }

    [Fact]
    public void PromptflowJs_PhotoStoryUndoGuard_LetsTextInputsKeepNativeUndo()
    {
        var js = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "wwwroot", "promptflow.js"));
        var at = js.IndexOf("window.pfsPhotoStoryUndoGuard", StringComparison.Ordinal);
        Assert.True(at > 0, "pfsPhotoStoryUndoGuard 미결선");
        var start = js.LastIndexOf("(function () {", at, StringComparison.Ordinal);
        var block = js[start..at];
        foreach (var marker in new[]
                 {
                     "window.addEventListener('keydown'", "}, true);",                         // window 캡처 단계 = Blazor document 위임보다 먼저
                     "tag === 'TEXTAREA'", "tag !== 'INPUT'", "el.isContentEditable",
                     "checkbox: 1", "range: 1",                                                  // 슬라이더 · 체크박스는 카드 히스토리 유지
                     "t.closest('[data-photo-story]')", "e.stopPropagation()",
                     "k === 'z' || k === 'y'", "e.ctrlKey || e.metaKey", "e.altKey",
                 })
            Assert.Contains(marker, block);
        Assert.DoesNotContain("preventDefault", block);                                          // 브라우저 텍스트 되돌리기(기본 동작)는 막지 않는다
        var page = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "Blazor", "Pages", "PhotoStory.razor"));
        Assert.Contains("data-photo-story=\"1\"", page);                                         // 가드 범위 = 포토 스토리 루트
        Assert.Contains("pfsPhotoStoryUndoGuard", page);
    }

    [Fact]
    public async Task Render_HybridVideoPlusStills_UsesFocalFraming_AndPreviewRunsSinglePassUltrafast()
    {
        var project = new PhotoStoryProject { Title = "하이브리드", BrandOutro = false, TransitionSfx = false };
        project.Cards.AddRange(Cards(4));
        project.Cards[1].ImagePath = Media("wan22.mp4");
        project.Cards[2].MotionKey = "whip_pan";
        project.Cards[0].Caption = "첫 장면";
        var bgm = new StitchBgm(Media("bgm.mp3"), 50);
        var focalAsked = new List<string>();
        Func<string, string, string, CancellationToken, Task<SubjectFocalPoint?>> focal = (_, img, _, _) =>
        {
            lock (focalAsked) focalAsked.Add(Path.GetFileName(img));
            return Task.FromResult<SubjectFocalPoint?>(new SubjectFocalPoint(0.8, 0.3, 16 / 9.0, 0.9));
        };

        // ── 본 렌더: 1080p · veryfast · 라우드니스 실측(2패스) ──
        var calls = new List<string[]>();
        var measured = 0;
        FFmpegVideoStitchService.FfmpegLoudnessProber loud = (_, _, _) => { Interlocked.Increment(ref measured); return Task.FromResult<FFmpegVideoStitchService.LoudnessMeasurement?>(new(-20, -3, 5, -30, 0.2)); };
        var masterProbes = new List<string>();
        var master = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls), 1920, 1080, loud, masterProbes)) { FocalAnalyzer = focal }
            .RenderAsync(project, Path.Combine(_dir, "m", "h_full.mp4"), bgm, null);
        Assert.Equal(4, masterProbes.Count(p => p == "duration"));                                                 // 본 렌더는 컷을 전부 실측
        Assert.Equal(4, masterProbes.Count(p => p == "probe"));
        var burn = Assert.Single(calls, a => a.Contains("-vf") && a[Array.IndexOf(a, "-vf") + 1].StartsWith(MotionFilterCompiler.FilmGrainFilter + ",subtitles=", StringComparison.Ordinal));   // 🎞 그레인 → 번인 패스
        Assert.Equal(("veryfast", "18"), (burn[Array.IndexOf(burn, "-preset") + 1], burn[Array.IndexOf(burn, "-crf") + 1]));

        Assert.True(master.Ok, master.Message);
        Assert.StartsWith("📸 포토 스토리 4장", master.Message);
        Assert.Contains("🎬 AI 영상 1컷 + 스틸 3컷 하이브리드", master.Message);
        Assert.Contains("🎯 피사체 프레이밍 3장", master.Message);
        Assert.Contains("휩 팬 전환 1곳", master.Message);
        Assert.Equal(3, focalAsked.Count);                                                                         // 사진만 분석(영상 제외)
        Assert.DoesNotContain("wan22.mp4", focalAsked);
        var clips = calls.Where(IsClip).OrderBy(a => a[^1], StringComparer.Ordinal).ToList();
        Assert.Equal(4, clips.Count);
        Assert.Contains("x='clip((iw-iw/zoom)*0.8+iw*", Graph(clips[0]));                                         // 16:9 사진 → 캔버스 좌표 그대로(🤲 핸드헬드 흔들림 가산)
        Assert.Contains("y='clip((ih-ih/zoom)*0.3+ih*", Graph(clips[0]));
        Assert.Contains("tpad=stop_mode=clone", Graph(clips[1]));                                                  // 🎬 영상 컷 = 정규화
        Assert.DoesNotContain("zoompan", Graph(clips[1]));
        Assert.All(clips, a => Assert.Equal(PhotoStoryRenderProfile.IntermediatePreset, a[Array.IndexOf(a, "-preset") + 1]));   // 자막 번인 확정 → ⚡ 중간 컷 경량 인코딩
        Assert.True(measured >= 1);                                                                               // 2패스 loudnorm 실측
        var whip = Assert.Single(calls, a => a.Contains("-filter_complex") && Graph(a).Contains("xfade=transition=wiperight", StringComparison.Ordinal));
        Assert.Equal("veryfast", whip[Array.IndexOf(whip, "-preset") + 1]);

        // ── ⚡ 프리뷰: 854x480 · ultrafast · 1패스 오디오 ──
        var pcalls = new List<string[]>();
        measured = 0;
        project.SubjectFraming = false;                                                                            // 꺼 두면 분석도 안 한다
        focalAsked.Clear();
        var previewProbes = new List<string>();
        var preview = await new PhotoStoryService(() => "ffmpeg", Recorder(pcalls), Stitcher(Recorder(pcalls), 854, 480, loud, previewProbes)) { FocalAnalyzer = focal }
            .RenderWithProfileAsync(project, Path.Combine(_dir, "p", "h_preview.mp4"), bgm, null, PhotoStoryRenderProfile.Preview);
        Assert.Empty(previewProbes);                                                                               // ⚡ 직접 만든 표준 클립 → 컷별 ffprobe(길이·해상도·규격) 생략
        var pburn = Assert.Single(pcalls, a => a.Contains("-vf") && a[Array.IndexOf(a, "-vf") + 1].StartsWith(MotionFilterCompiler.FilmGrainFilter + ",subtitles=", StringComparison.Ordinal));
        Assert.Equal(("ultrafast", "28"), (pburn[Array.IndexOf(pburn, "-preset") + 1], pburn[Array.IndexOf(pburn, "-crf") + 1]));
        Assert.Contains("직통 복사 2컷", preview.Message);                                                         // 휩 팬 묶음 밖 2컷은 재인코딩 없이 합본

        Assert.True(preview.Ok, preview.Message);
        Assert.StartsWith("⚡ 초고속 프리뷰 4컷 · 854x480", preview.Message);
        Assert.Empty(focalAsked);
        Assert.DoesNotContain("피사체 프레이밍", preview.Message);
        var pclips = pcalls.Where(IsClip).ToList();
        Assert.Equal(4, pclips.Count);
        Assert.All(pclips, a => Assert.Equal("ultrafast", a[Array.IndexOf(a, "-preset") + 1]));
        Assert.All(pclips, a => Assert.Contains("854", Graph(a)));
        var pwhip = Assert.Single(pcalls, a => a.Contains("-filter_complex") && Graph(a).Contains("xfade=transition=wiperight", StringComparison.Ordinal));
        Assert.Equal("ultrafast", pwhip[Array.IndexOf(pwhip, "-preset") + 1]);                                     // 합본 세그먼트도 같은 인코더 설정
        Assert.Equal(0, measured);                                                                                 // 1패스 — 라우드니스 실측 생략
        var mix = pcalls.Last(a => a.Contains("-filter_complex") && Graph(a).Contains("loudnorm=", StringComparison.Ordinal));
        Assert.Contains(FFmpegVideoStitchService.LoudnessNormalizeFilter, Graph(mix));                             // 단일 패스 loudnorm 은 그대로
        Assert.Empty(Directory.GetDirectories(Path.Combine(_dir, "p")));
    }

    [Fact]
    public async Task ViewModel_RenderPreview_KeepsMasterResultSeparate()
    {
        var calls = new List<string[]>();
        using var vm = Vm(new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls), 854, 480)));
        vm.AddPhotos(new[] { Media("v0.jpg"), Media("v1.mp4"), Media("v2.jpg") });

        var pv = await vm.RenderPreviewAsync(Path.Combine(_dir, "vp", "a_preview.mp4"));

        Assert.True(pv!.Ok, pv.Message);
        Assert.Equal(pv.OutputPath, vm.LastPreviewPath);
        Assert.Null(vm.LastOutputPath);                                                                            // 본 렌더 결과와 별도
        Assert.StartsWith("⚡ 초고속 프리뷰", vm.Status);
        Assert.All(calls.Where(IsClip), a => Assert.Equal("ultrafast", a[Array.IndexOf(a, "-preset") + 1]));
        Assert.False(vm.IsBusy);
    }

    // ───────────── 7. 화면 결선(소스 가드) ─────────────

    private static string Root
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d is not null && !File.Exists(Path.Combine(d.FullName, "CLAUDE.md"))) d = d.Parent;
            Assert.True(d is not null, "레포 루트(CLAUDE.md)를 찾을 수 없습니다.");
            return d!.FullName;
        }
    }

    [Fact]
    public void Page_WiresUndoRedoShortcuts_PreviewButton_BeatSnapAndFramingOptions()
    {
        var page = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "Blazor", "Pages", "PhotoStory.razor"));
        foreach (var marker in new[]
                 {
                     "data-pst-undo", "data-pst-redo", "data-pst-preview", "data-pst-focal", "data-pst-fill", "⚡ 초고속 프리뷰", "↩ 실행 취소", "↪ 다시 실행",
                     "Ctrl+Z", "Ctrl+Y", "@onkeydown=\"OnKey\"", "tabindex=\"0\"", "Vm.Undo()", "Vm.Redo()", "Vm.RenderPreviewAsync()", "Vm.AutoArrangeRhythmAsync()",
                     "e.CtrlKey", "_root.FocusAsync()", "🎬 영상",
                 })
            Assert.Contains(marker, page);
        // 글자 입력 칸은 브라우저 자체 되돌리기를 쓰도록 단축키 전파를 막는다(제목 · 아웃트로 2칸 · 카드 자막)
        Assert.Equal(4, page.Split("@onkeydown:stopPropagation=\"true\"").Length - 1);
    }

    // ───────────── 8. 실제 ffmpeg 실측(없으면 생략) ─────────────

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await o, await e);
    }

    private async Task<string> MakeAsync(string ff, string name, params string[] args)
    {
        var path = Path.Combine(_dir, name);
        var all = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        all.AddRange(args);
        all.Add(path);
        var r = await RunAsync(ff, all.ToArray());
        Assert.True(r.Code == 0 && File.Exists(path), name + ": " + r.Err);
        return path;
    }

    /// <summary>120 BPM 클릭 트랙(0.25초부터 0.5초 간격 1kHz 30ms 버스트) — 실제 음원 파일.</summary>
    private Task<string> ClickWavAsync(string ff, string name, int seconds)
        => MakeAsync(ff, name, "-f", "lavfi", "-i", "aevalsrc='0.02*sin(2*PI*220*t)+0.8*sin(2*PI*1000*t)*lt(mod(t+0.25,0.5),0.03)':s=44100:d=" + seconds.ToString(Inv), "-ac", "2");

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_BeatSnap_DetectsRealBgmBeats_AndAlignsCutBoundariesToThem()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var bgm = await ClickWavAsync(ff, "click120.wav", 16);
        var silent = await MakeAsync(ff, "silent.wav", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "6");

        var service = new PhotoStoryService(() => ff, null, null);
        var analysis = await service.AnalyzeBeatsAsync(bgm);

        Assert.NotNull(analysis);
        Assert.True(analysis!.HasBeats);
        Assert.InRange(analysis.Bpm, 117, 123);
        Assert.Equal(16, analysis.DurationSec, 1);
        Assert.All(analysis.Beats, t => Assert.True(GridError(t, 0.5, 0.25) <= 0.035, "비트 " + t.ToString("0.000", Inv)));
        Assert.False((await service.AnalyzeBeatsAsync(silent))!.HasBeats);                                         // 무음 BGM
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "pfs_*" + AudioBeatDetector.PcmSuffix).Where(f => File.GetLastWriteTimeUtc(f) > DateTime.UtcNow.AddSeconds(-2)));

        // 뷰모델 — 실제 음원으로 ✨ 스토리 리듬 자동 배치
        using var vm = Vm(service);
        vm.AddPhotos(Enumerable.Range(0, 9).Select(i => Media("r" + i.ToString(Inv) + ".jpg")).ToArray());
        vm.Project.BgmId = BuiltInBgmLibraryService.LocalFileId;
        vm.Project.BgmPath = bgm;
        vm.NotifyOptionsChanged();
        Assert.True(await vm.AutoArrangeRhythmAsync());
        Assert.Contains("🥁 비트 스냅 9/9컷", vm.Status);
        var durs = vm.Cards.Select(c => c.DurationSec).ToArray();
        Assert.All(durs, d => Assert.InRange(d, 1.5, 4.5));
        // 16초 음원이 반복 재생되므로 16초 뒤 박자 위상은 (16 mod 0.5 = 0) 그대로 이어진다
        Assert.All(Boundaries(durs, PhotoStoryComposer.WhipCutIndices(vm.Cards)), b => Assert.True(GridError(b, 0.5, 0.25) <= 0.07, "경계 " + b.ToString("0.000", Inv)));

        vm.Project.BgmPath = silent;                                                                               // 무음 → 고정 리듬 폴백
        vm.NotifyOptionsChanged();
        Assert.True(await vm.AutoArrangeRhythmAsync());
        Assert.Equal(PhotoStoryComposer.ArrangeRhythm(9).DurationsSec, vm.Cards.Select(c => c.DurationSec).ToArray());
        Assert.Contains("고정 리듬 유지", vm.Status);
    }

    private static async Task<byte[]> FirstFrameGrayAsync(string ff, string video, string outPath)
    {
        var r = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-i", video, "-frames:v", "1", "-vf", "scale=128:72,format=gray", "-f", "rawvideo", "-pix_fmt", "gray", outPath);
        Assert.True(r.Code == 0, r.Err);
        return await File.ReadAllBytesAsync(outPath);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_FocalPoint_FindsOffCenterSubject_AndFillCropKeepsItInFrame()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        // 세로 사진(900x1600) — 어두운 배경 위쪽 1/5 지점에 밝은 격자 패치(얼굴 대역). 16:9 정중앙 크롭이면 화면 밖으로 잘린다.
        var photo = await MakeAsync(ff, "portrait.png", "-f", "lavfi", "-i", "color=c=0x202020:s=900x1600",
            "-vf", "drawbox=x=480:y=180:w=300:h=300:color=white:t=fill,drawbox=x=540:y=240:w=60:h=60:color=black:t=fill,drawbox=x=660:y=360:w=60:h=60:color=black:t=fill", "-frames:v", "1");

        var focal = await ImageFocalPointAnalyzer.AnalyzeFileAsync(ff, photo, _dir);

        Assert.NotNull(focal);
        Assert.InRange(focal!.Value.X, 630 / 900.0 - 0.07, 630 / 900.0 + 0.07);                                    // 패치 중심 x = 630
        Assert.InRange(focal.Value.Y, 330 / 1600.0 - 0.05, 330 / 1600.0 + 0.05);                                   // 패치 중심 y = 330
        Assert.Equal(900 / 1600.0, focal.Value.Aspect, 2);
        Assert.Empty(Directory.GetFiles(_dir, "*" + ImageFocalPointAnalyzer.GraySuffix));                          // 임시 프레임 정리

        // 화면 채움 클립 2개 — 피사체 중심 크롭 vs 정중앙 크롭
        var tracked = Path.Combine(_dir, "tracked.mp4");
        var centered = Path.Combine(_dir, "centered.mp4");
        var pv = PhotoStoryRenderProfile.Preview;
        var a = await RunAsync(ff, PhotoStoryComposer.BuildStillClipArgs(photo, "zoom_in", 1.5, 854, 480, false, tracked, pv, fill: true, focal.Value)!);
        Assert.True(a.Code == 0, a.Err);
        var b = await RunAsync(ff, PhotoStoryComposer.BuildStillClipArgs(photo, "zoom_in", 1.5, 854, 480, false, centered, pv, fill: true, SubjectFocalPoint.Center)!);
        Assert.True(b.Code == 0, b.Err);

        var withSubject = await FirstFrameGrayAsync(ff, tracked, Path.Combine(_dir, "t.gray"));
        var without = await FirstFrameGrayAsync(ff, centered, Path.Combine(_dir, "c.gray"));
        Assert.True(withSubject.Count(v => v > 180) > 300, "피사체 중심 크롭인데 밝은 피사체가 화면에 없음");
        Assert.True(without.Count(v => v > 180) == 0, "정중앙 크롭 대조군에 피사체가 보임(테스트 전제 오류)");
        // 크롭된 화면 안에서 피사체는 세로 가운데 근처에 온다
        var inFrame = ImageFocalPointAnalyzer.Analyze(withSubject, 128, 72);
        Assert.InRange(inFrame.Y, 0.30, 0.70);

        // 줌 끝 프레임에서도 피사체가 남는다(고정점이 피사체 쪽)
        var last = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-sseof", "-0.1", "-i", tracked, "-frames:v", "1", "-vf", "scale=128:72,format=gray", "-f", "rawvideo", "-pix_fmt", "gray", Path.Combine(_dir, "l.gray"));
        Assert.True(last.Code == 0, last.Err);
        Assert.True((await File.ReadAllBytesAsync(Path.Combine(_dir, "l.gray"))).Count(v => v > 180) > 300);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_Preview_TwentyPhotoStoryWithBeatSnappedRhythm_Renders480pFlowCheck()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var probe = Path.Combine(Path.GetDirectoryName(ff)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(probe)) return;

        // 사진 20장(가로·세로 섞음) + 120 BPM BGM → ✨ 리듬 자동 배치(비트 스냅) → ⚡ 프리뷰
        var landscape = await MakeAsync(ff, "t_land.jpg", "-f", "lavfi", "-i", "testsrc2=s=1600x1200", "-frames:v", "1");
        var portrait = await MakeAsync(ff, "t_port.jpg", "-f", "lavfi", "-i", "smptebars=s=900x1600", "-frames:v", "1");
        var paths = new string[20];
        for (var i = 0; i < paths.Length; i++)
        {
            paths[i] = Path.Combine(_dir, "t" + i.ToString("00", Inv) + ".jpg");
            File.Copy(i % 3 == 0 ? portrait : landscape, paths[i]);
        }
        var bgm = await ClickWavAsync(ff, "t_bgm.wav", 20);
        using var vm = Vm(new PhotoStoryService(() => ff, null, null));
        Assert.Equal(20, vm.AddPhotos(paths));
        vm.Project.BgmId = BuiltInBgmLibraryService.LocalFileId;
        vm.Project.BgmPath = bgm;
        vm.Project.BgmVolumePct = 60;
        vm.NotifyOptionsChanged();
        Assert.True(await vm.AutoArrangeRhythmAsync());
        Assert.Contains("🥁 비트 스냅 20/20컷", vm.Status);
        vm.Project.BrandOutro = false;
        vm.SetCaption(1, "박자에 맞춘 두 번째 컷");
        var expected = vm.EstimatedSeconds;

        var output = Path.Combine(_dir, "tw", "twenty_preview.mp4");
        var sw = Stopwatch.StartNew();
        var r = await vm.RenderPreviewAsync(output);
        _output.WriteLine("⚡ 20장 프리뷰 " + sw.Elapsed.TotalSeconds.ToString("0.0", Inv) + "초 (영상 " + expected.ToString("0.0", Inv) + "초)");   // 기록만 — 벽시계 단언 없음

        Assert.True(r!.Ok, r.Message);
        Assert.StartsWith("⚡ 초고속 프리뷰 20컷 · 854x480", r.Message);
        Assert.Contains("휩 팬 전환 4곳", r.Message);
        Assert.Equal(output, vm.LastPreviewPath);
        var info = await RunAsync(probe, "-v", "error", "-show_entries", "format=duration:stream=codec_name,width,height,r_frame_rate", "-of", "default=nw=1", output);
        foreach (var expect in new[] { "codec_name=h264", "width=854", "height=480", "r_frame_rate=24/1", "codec_name=aac" })
            Assert.Contains(expect, info.Out);
        var dur = double.Parse(info.Out.Split('\n').First(l => l.StartsWith("duration=", StringComparison.Ordinal)).Trim()["duration=".Length..], Inv);
        Assert.InRange(dur, expected - 0.4, expected + 0.4);
        var decode = await RunAsync(ff, "-hide_banner", "-v", "error", "-i", output, "-f", "null", "-");
        Assert.True(decode.Code == 0 && decode.Err.Trim().Length == 0, "디코딩 오류: " + decode.Err);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_dir, "tw")));
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_PreviewAndMaster_ComposeHybridMp4PlusStills_IntoOneCleanTimeline()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var probe = Path.Combine(Path.GetDirectoryName(ff)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(probe)) return;

        // 스틸 3장(가로·세로) + Wan 2.2 풍 AI 영상(832x480 · 16fps · 2초 · 음성 포함) + 120 BPM BGM
        var s0 = await MakeAsync(ff, "h0.jpg", "-f", "lavfi", "-i", "testsrc2=s=1600x1200", "-frames:v", "1");
        var s1 = await MakeAsync(ff, "h1.png", "-f", "lavfi", "-i", "testsrc2=s=900x1600", "-frames:v", "1");
        var s2 = await MakeAsync(ff, "h2.jpg", "-f", "lavfi", "-i", "smptebars=s=1920x1080", "-frames:v", "1");
        var wan = await MakeAsync(ff, "wan22.mp4", "-f", "lavfi", "-i", "testsrc=s=832x480:r=16:d=2", "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");
        var bgm = await ClickWavAsync(ff, "bgm.wav", 12);

        var project = new PhotoStoryProject { Title = "하이브리드 실측", BrandOutro = false, TransitionSfx = false };
        project.Cards.Add(new PhotoStoryCard { ImagePath = s0, DurationSec = 2.0, MotionKey = "overshoot", Caption = "오프닝" });
        project.Cards.Add(new PhotoStoryCard { ImagePath = wan, DurationSec = 3.0, Caption = "AI 영상 컷" });          // 2초 영상 → 3초 카드(마지막 프레임 유지)
        project.Cards.Add(new PhotoStoryCard { ImagePath = s1, DurationSec = 2.0, MotionKey = "whip_pan" });
        project.Cards.Add(new PhotoStoryCard { ImagePath = s2, DurationSec = 2.0, MotionKey = "zoom_out" });
        const double expected = 2.0 + 3.0 + 2.0 + 2.0 - 0.30;
        var service = new PhotoStoryService(() => ff, null, null);

        async Task<double> VerifyAsync(PhotoStoryResult r, string output, int w, int h, string dir)
        {
            Assert.True(r.Ok, r.Message);
            Assert.Contains("🎬 AI 영상 1컷 + 스틸 3컷 하이브리드", r.Message);
            Assert.Contains("휩 팬 전환 1곳", r.Message);
            Assert.Contains("자막 번인", r.Message);
            Assert.Contains("BGM 믹싱", r.Message);
            Assert.Empty(Directory.GetDirectories(dir));                                                           // 작업/세션 폴더 정리
            var info = await RunAsync(probe, "-v", "error", "-show_entries", "format=duration:stream=codec_type,codec_name,pix_fmt,width,height,r_frame_rate,sample_rate", "-of", "default=nw=1", output);
            foreach (var expect in new[] { "codec_name=h264", "pix_fmt=yuv420p", "width=" + w.ToString(Inv), "height=" + h.ToString(Inv), "r_frame_rate=24/1", "codec_name=aac", "sample_rate=44100" })
                Assert.Contains(expect, info.Out);
            Assert.Equal(1, info.Out.Split('\n').Count(l => l.Trim() == "codec_type=video"));                      // 단일 비디오 스트림
            var dur = double.Parse(info.Out.Split('\n').First(l => l.StartsWith("duration=", StringComparison.Ordinal)).Trim()["duration=".Length..], Inv);
            Assert.InRange(dur, expected - 0.25, expected + 0.25);
            // 전 구간 디코딩 — 컷 결합부(스틸 ↔ 영상 ↔ 휩 팬)에서 오류·타임스탬프 역전이 없어야 한다
            var decode = await RunAsync(ff, "-hide_banner", "-v", "error", "-i", output, "-f", "null", "-");
            Assert.True(decode.Code == 0 && decode.Err.Trim().Length == 0, "디코딩 오류: " + decode.Err);
            var frames = await RunAsync(probe, "-v", "error", "-count_frames", "-select_streams", "v:0", "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", output);
            Assert.InRange(int.Parse(frames.Out.Trim().TrimEnd(','), Inv), (int)((expected - 0.25) * 24), (int)((expected + 0.25) * 24));
            return dur;
        }

        // ⚡ 초고속 프리뷰 — 854x480
        var pdir = Path.Combine(_dir, "rp");
        var pout = Path.Combine(pdir, "hy_preview.mp4");
        var sw = Stopwatch.StartNew();
        var preview = await service.RenderWithProfileAsync(project, pout, new StitchBgm(bgm, 60), null, PhotoStoryRenderProfile.Preview);
        var previewSec = sw.Elapsed.TotalSeconds;
        await VerifyAsync(preview, pout, 854, 480, pdir);
        Assert.StartsWith("⚡ 초고속 프리뷰 4컷 · 854x480", preview.Message);

        // 🎬 영상 컷 구간(2.0~5.0초)의 한가운데와 끝 — 원본 2초를 넘긴 뒤에도 화면이 유지된다(검은 화면 아님)
        foreach (var at in new[] { "2.6", "4.6" })
        {
            var gray = Path.Combine(_dir, "v" + at + ".gray");
            var g = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-ss", at, "-i", pout, "-frames:v", "1", "-vf", "scale=128:72,format=gray", "-f", "rawvideo", "-pix_fmt", "gray", gray);
            Assert.True(g.Code == 0, g.Err);
            Assert.True((await File.ReadAllBytesAsync(gray)).Average(v => (double)v) > 40, at + "초 화면이 비어 있음");
        }

        // 🚀 본 렌더 — 1920x1080 · 2패스 loudnorm
        var mdir = Path.Combine(_dir, "rm");
        var mout = Path.Combine(mdir, "hy_full.mp4");
        sw.Restart();
        var master = await service.RenderAsync(project, mout, new StitchBgm(bgm, 60), null);
        var masterSec = sw.Elapsed.TotalSeconds;
        await VerifyAsync(master, mout, 1920, 1080, mdir);
        Assert.StartsWith("📸 포토 스토리 4장", master.Message);

        // 프리뷰는 파일이 훨씬 작다(해상도·프리셋). 소요 시간은 출력으로 기록
        Assert.True(new FileInfo(pout).Length < new FileInfo(mout).Length, "프리뷰 파일이 본 렌더보다 큼");
        _output.WriteLine("⚡ 프리뷰 " + previewSec.ToString("0.0", Inv) + "초 · 🚀 본 렌더 " + masterSec.ToString("0.0", Inv) + "초");   // 벽시계는 단언하지 않고 기록만(병렬 실행 변동)
    }
}
