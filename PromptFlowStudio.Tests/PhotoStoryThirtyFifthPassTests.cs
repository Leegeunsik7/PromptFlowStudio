using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 35차 — ① 🧠 로컬 깊이 모델 우선 · 휴리스틱 폴백(<see cref="LocalDepthModelGenerator"/> · <see cref="DepthMapPipeline"/>) · 깊이 출처가 캐시 칸 이름 · 메타 · 컷 캐시 키에 반영
/// ② 🧠 모델 칸 깊이 맵 = 전경 · 중경 · 배경 3레이어(구간 마스크) ③ 타원 · 2레이어 깊이 컷 그래프는 34차와 문자열까지 동일(속도 후보 미채택 → 컷 캐시 유지).
/// 이 클래스는 가짜 실행기 · 순수 함수만 — 실 ffmpeg 실측은 <see cref="PhotoStoryThirtyFifthPassRealFfmpegTests"/>.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryThirtyFifthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_35th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryThirtyFifthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Text(string name, string content)
    {
        var p = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    /// <summary>헤더 검사(<see cref="DepthMapInspector"/>)를 통과하는 최소 PNG(시그니처 + IHDR 16×16 회색 8비트).</summary>
    internal static byte[] TinyPng(byte marker = 0)
        => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 16, 0, 0, 0, 16, 8, 0, 0, 0, 0, 0, 0, 0, marker];

    private LocalDepthModelOptions Options(string modelContent = "onnx-v1")
        => new(Text("venv/python.exe", "py"), Text("depth_anything_v2.py", "# runner"), Text("model.onnx", modelContent)) { OverlapInputPrep = false };   // 이 클래스 = 종전 순서(입력 → 러너) 경로 · 선기동은 36차 테스트

    /// <summary>가짜 모델 러너 — 매니페스트의 출력 경로마다 정상 PNG 를 쓴다. 호출 인자를 기록.</summary>
    private static DepthModelRunner FakeModel(List<string[]> calls, bool succeed = true, bool writeOutputs = true) => (exe, args, _) =>
    {
        lock (calls) calls.Add([exe, .. args]);
        if (writeOutputs)
        {
            var manifest = args[Array.IndexOf(args.ToArray(), "--manifest") + 1];
            foreach (var line in File.ReadAllLines(manifest))
            {
                var parts = line.Split('\t');
                Assert.Equal(2, parts.Length);
                Assert.True(File.Exists(parts[0]), "모델 입력 PNG 가 먼저 준비돼 있어야 합니다");
                File.WriteAllBytes(parts[1], TinyPng(7));
            }
        }
        return Task.FromResult(succeed);
    };

    /// <summary>가짜 ffmpeg — 모델 입력 PNG 준비 호출(마지막 인자 = 출력)에 파일만 만든다.</summary>
    private static readonly FfmpegRunner FakeFfmpeg = (_, args, _) =>
    {
        File.WriteAllBytes(args[^1], TinyPng());
        return Task.FromResult(true);
    };

    // ───────────── 1. 🗂 캐시 칸 이름 · 출처 ─────────────

    [Fact]
    public void Store_ModelSlot_SitsBesideTheHeuristicSlot_AndTheNameCarriesTheSource()
    {
        var photo = Text("IMG_0001.jpg", "photo-bytes");
        var cache = Path.Combine(_dir, "depth-maps");
        var heuristic = DepthSidecarStore.CachePathFor(cache, photo)!;
        var model = DepthSidecarStore.ModelCachePathFor(cache, photo)!;
        Assert.EndsWith(".depth.png", heuristic);
        Assert.Equal(heuristic[..^".depth.png".Length] + ".model.depth.png", model);                 // 같은 지문 · 다른 칸
        Assert.Equal(heuristic[..^".depth.png".Length] + ".model.json", DepthSidecarStore.ModelMetaPathFor(model));
        Assert.Null(DepthSidecarStore.ModelMetaPathFor(heuristic));

        Assert.Equal(DepthMapSource.Model, DepthSidecarStore.SourceOf(model));
        Assert.Equal(DepthMapSource.Heuristic, DepthSidecarStore.SourceOf(heuristic));
        Assert.Equal(DepthMapSource.Sidecar, DepthSidecarStore.SourceOf(Path.Combine(_dir, "IMG_0001.depth.png")));       // 사진 옆 사이드카
        Assert.Equal(DepthMapSource.Sidecar, DepthSidecarStore.SourceOf(Path.Combine(_dir, "IMG_0001.model.depth.png")));   // 캐시 이름(depth_…)이 아니면 모델 칸이 아니다
        Assert.Equal(DepthMapSource.None, DepthSidecarStore.SourceOf(null));
        Assert.Equal(DepthMapSource.None, DepthSidecarStore.SourceOf("  "));
        Assert.Equal(("model", "heuristic", "sidecar", "none"),
                     (DepthSidecarStore.SourceTag(DepthMapSource.Model), DepthSidecarStore.SourceTag(DepthMapSource.Heuristic), DepthSidecarStore.SourceTag(DepthMapSource.Sidecar), DepthSidecarStore.SourceTag(DepthMapSource.None)));
        Assert.Null(DepthSidecarStore.ModelCachePathFor(null, photo));
        Assert.Null(DepthSidecarStore.ModelCachePathFor(cache, Path.Combine(_dir, "missing.jpg")));
    }

    [Fact]
    public void Provider_Prefers_Sidecar_ThenModelSlot_ThenHeuristicSlot()
    {
        var photo = Text("a.jpg", "photo-a");
        var cache = Path.Combine(_dir, "depth-maps");
        Directory.CreateDirectory(cache);
        var provider = new SidecarDepthMapProvider(cache);
        Assert.Null(provider.Find(photo));

        var heuristic = DepthSidecarStore.CachePathFor(cache, photo)!;
        File.WriteAllBytes(heuristic, TinyPng(1));
        Assert.Equal(heuristic, provider.Find(photo));

        var model = DepthSidecarStore.ModelCachePathFor(cache, photo)!;
        File.WriteAllBytes(model, TinyPng(2));
        Assert.Equal(model, provider.Find(photo));                                    // 모델 칸 우선
        Assert.Equal(heuristic, DepthSidecarStore.FindCached(cache, photo));          // 휴리스틱 칸은 그대로(덮어쓰지 않음)

        var sidecar = Text("a.depth.png", "x");
        Assert.Equal(sidecar, provider.Find(photo));                                  // 사진 옆 사이드카가 최우선

        File.Delete(sidecar);
        File.Delete(model);
        Assert.Equal(heuristic, provider.Find(photo));                                // 모델 파일을 지우면 휴리스틱으로 되돌아간다
    }

    // ───────────── 2. 🧠 모델 설정 · 표지 ─────────────

    [Fact]
    public void Options_NeedAllThreePaths_AndFallBackInstantlyWithAReason()
    {
        var o = Options();
        var env = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Get(string k) => env.TryGetValue(k, out var v) ? v : null;

        Assert.Null(LocalDepthModelOptions.FromValues(Get, out var why));
        Assert.Contains("깊이 모델 미설정", why);

        env[LocalDepthModelOptions.PythonEnvVar] = o.PythonPath;
        env[LocalDepthModelOptions.ScriptEnvVar] = o.ScriptPath;
        env[LocalDepthModelOptions.ModelEnvVar] = Path.Combine(_dir, "nope.onnx");
        Assert.Null(LocalDepthModelOptions.FromValues(Get, out why));
        Assert.Equal("깊이 모델 파일 없음", why);

        env[LocalDepthModelOptions.ModelEnvVar] = o.ModelPath;
        var got = LocalDepthModelOptions.FromValues(Get, out why)!;
        Assert.Equal("", why);
        Assert.Equal((LocalDepthModelOptions.DefaultModelId, true, "auto", LocalDepthModelOptions.DefaultTimeoutSec), (got.ModelId, got.Fp16, got.Device, got.TimeoutSec));

        env[LocalDepthModelOptions.Fp16EnvVar] = "0";
        env[LocalDepthModelOptions.DeviceEnvVar] = " CUDA ";
        env[LocalDepthModelOptions.ModelIdEnvVar] = "depth-anything-v2-base";
        env[LocalDepthModelOptions.TimeoutEnvVar] = "999999";
        got = LocalDepthModelOptions.FromValues(Get, out _)!;
        Assert.Equal(("depth-anything-v2-base", false, "cuda", 3600), (got.ModelId, got.Fp16, got.Device, got.TimeoutSec));

        env[LocalDepthModelOptions.DeviceEnvVar] = "tpu";
        Assert.Equal("auto", LocalDepthModelOptions.FromValues(Get, out _)!.Device);   // 모르는 값 = auto
    }

    [Fact]
    public void ModelTag_ChangesWithTheModelFile_TheId_AndThePrecision()
    {
        var o = Options("onnx-v1");
        var tag = o.ModelTag;
        Assert.StartsWith("depth-anything-v2-small|7|", tag);
        Assert.EndsWith("|fp16", tag);
        Assert.NotEqual(tag, (o with { ModelId = "depth-anything-v2-base" }).ModelTag);
        Assert.NotEqual(tag, (o with { Fp16 = false }).ModelTag);
        File.WriteAllText(o.ModelPath, "onnx-v2-bigger");
        Assert.NotEqual(tag, o.ModelTag);                                             // 모델 파일 교체
        Assert.Equal("", (o with { ModelPath = Path.Combine(_dir, "gone.onnx") }).ModelTag);
    }

    [Fact]
    public void RunnerArgs_AndInputArgs_AreStable()
    {
        var o = Options() with { Device = "cuda" };
        Assert.Equal([o.ScriptPath, "--manifest", "m.tsv", "--model", o.ModelPath, "--device", "cuda", "--width", "512", "--fp16"], LocalDepthModelGenerator.BuildRunnerArgs(o, "m.tsv"));
        Assert.DoesNotContain("--fp16", LocalDepthModelGenerator.BuildRunnerArgs(o with { Fp16 = false }, "m.tsv"));
        var a = LocalDepthModelGenerator.BuildInputArgs("in.heic", "out.png");
        Assert.Equal("scale='min(1036,iw)':-2:flags=area,format=rgb24", a[Array.IndexOf(a, "-vf") + 1]);
        Assert.Equal("out.png", a[^1]);
    }

    // ───────────── 3. 🧠 모델 칸 생성 · 메타 · 모델 교체 · 실패 ─────────────

    [Fact]
    public async Task Model_WritesTheModelSlotAndMeta_SkipsWhenCurrent_AndRegeneratesWhenTheModelChanges()
    {
        var photos = new[] { Text("a.jpg", "photo-a"), Text("b.jpg", "photo-b"), Text("c.jpg", "photo-c") };
        Text("c.depth.png", "user sidecar");                                           // c 는 사용자 사이드카 보유 → 건드리지 않는다
        var cache = Path.Combine(_dir, "depth-maps");
        var o = Options();
        var calls = new List<string[]>();

        var first = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache, FakeModel(calls), FakeFfmpeg);
        Assert.Equal(new DepthModelBatch(2, 1, 0, ""), first);
        Assert.Single(calls);                                                          // 프로세스 1회(모델 로드 1회)로 2장
        Assert.Equal(o.PythonPath, calls[0][0]);
        foreach (var p in photos[..2])
        {
            var slot = DepthSidecarStore.FindCachedModel(cache, p)!;
            Assert.NotNull(slot);
            Assert.Equal(DepthMapSource.Model, DepthSidecarStore.SourceOf(slot));
            Assert.Equal(o.ModelTag, LocalDepthModelGenerator.ReadModelTag(slot));
            var meta = File.ReadAllText(DepthSidecarStore.ModelMetaPathFor(slot)!);
            Assert.Contains("\"source\":\"model\"", meta);
            Assert.Contains("\"modelId\":\"depth-anything-v2-small\"", meta);
            Assert.Contains("\"fp16\":true", meta);
        }
        Assert.Null(DepthSidecarStore.FindCachedModel(cache, photos[2]));
        Assert.Equal(4, Directory.GetFiles(cache).Length);                             // PNG 2 + 메타 2 · 임시 파일 없음
        Assert.Equal("--manifest", calls[0][2]);
        Assert.False(Directory.Exists(Path.GetDirectoryName(calls[0][3])));           // 작업 폴더(모델 입력 PNG · 매니페스트) 정리

        // 같은 모델 = 전부 건너뜀(프로세스 0회)
        var again = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache, FakeModel(calls), FakeFfmpeg);
        Assert.Equal(new DepthModelBatch(0, 3, 0, ""), again);
        Assert.Single(calls);

        // 모델 파일 교체 = 표지 불일치 → 다시 만든다(사이드카 컷은 여전히 제외)
        var oldBytes = File.ReadAllBytes(DepthSidecarStore.FindCachedModel(cache, photos[0])!);
        File.WriteAllText(o.ModelPath, "onnx-v2-replaced");
        var swapped = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache, (exe, args, ct) =>
        {
            lock (calls) calls.Add([exe, .. args]);
            foreach (var line in File.ReadAllLines(args[2])) File.WriteAllBytes(line.Split('\t')[1], TinyPng(9));   // 다른 내용
            return Task.FromResult(true);
        }, FakeFfmpeg);
        Assert.Equal(new DepthModelBatch(2, 1, 0, ""), swapped);
        Assert.Equal(2, calls.Count);
        var slotA = DepthSidecarStore.FindCachedModel(cache, photos[0])!;
        Assert.NotEqual(oldBytes, File.ReadAllBytes(slotA));
        Assert.Equal(o.ModelTag, LocalDepthModelGenerator.ReadModelTag(slotA));
    }

    [Fact]
    public async Task Model_Failures_AreCountedNotThrown_AndPartialOutputsAreKept()
    {
        var photos = new[] { Text("a.jpg", "photo-a"), Text("b.jpg", "photo-b") };
        var cache = Path.Combine(_dir, "depth-maps");
        var o = Options();
        var calls = new List<string[]>();

        // 종료 코드 실패 · 출력 없음
        var failed = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache, FakeModel(calls, succeed: false, writeOutputs: false), FakeFfmpeg);
        Assert.Equal((0, 0, 2), (failed.Generated, failed.Existing, failed.Failed));
        Assert.Equal("깊이 모델 실행 실패(종료 코드)", failed.NoteKo);
        Assert.False(Directory.Exists(cache) && Directory.GetFiles(cache).Length > 0);

        // 프로세스를 띄우지 못함(Python 없음) = 예외 격리
        var noPython = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache,
            (_, _, _) => throw new System.ComponentModel.Win32Exception(2), FakeFfmpeg);
        Assert.Equal((0, 2), (noPython.Generated, noPython.Failed));
        Assert.Contains("깊이 모델 실행 불가(Win32Exception)", noPython.NoteKo);

        // 불량 출력(PNG 아님) 1장 + 정상 1장 = 부분 구제
        var partial = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache, (_, args, _) =>
        {
            var lines = File.ReadAllLines(args[2]);
            File.WriteAllBytes(lines[0].Split('\t')[1], TinyPng(3));
            File.WriteAllText(lines[1].Split('\t')[1], "not a png");
            return Task.FromResult(false);   // 러너가 실패로 끝나도 이미 나온 정상 출력은 쓴다
        }, FakeFfmpeg);
        Assert.Equal((1, 0, 1), (partial.Generated, partial.Existing, partial.Failed));
        Assert.NotNull(DepthSidecarStore.FindCachedModel(cache, photos[0]));
        Assert.Null(DepthSidecarStore.FindCachedModel(cache, photos[1]));

        // 모델 입력 준비(ffmpeg) 실패 = 러너를 띄우지 않는다
        var before = calls.Count;
        var noInput = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, [photos[1]], cache, FakeModel(calls), (_, _, _) => Task.FromResult(false));
        Assert.Equal((0, 1, "모델 입력 준비 실패(ffmpeg)"), (noInput.Generated, noInput.Failed, noInput.NoteKo));
        Assert.Equal(before, calls.Count);

        // 캐시 폴더 없음 · 모델 파일 없음 = 즉시 실패 집계
        Assert.Equal(2, (await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, null, FakeModel(calls), FakeFfmpeg)).Failed);
        Assert.Equal("깊이 모델 파일 없음", (await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o with { ModelPath = Path.Combine(_dir, "gone.onnx") }, photos, cache, FakeModel(calls), FakeFfmpeg)).NoteKo);
    }

    [Fact]
    public async Task Model_Timeout_CutsTheRunnerAndCountsFailures_WhileCallerCancellationPropagates()
    {
        var photo = Text("a.jpg", "photo-a");
        var cache = Path.Combine(_dir, "depth-maps");
        // 시간 상한 = TimeoutSec + 사진당 20초 → −19 + 20 × 1장 = 1초(테스트 전용 값)
        var o = Options() with { TimeoutSec = 1 - LocalDepthModelOptions.PerImageTimeoutSec };
        var sw = Stopwatch.StartNew();
        var hung = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, [photo], cache, async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return true; }, FakeFfmpeg);
        Assert.Equal((0, 1, "깊이 모델 시간 초과"), (hung.Generated, hung.Failed, hung.NoteKo));
        Assert.True(sw.Elapsed.TotalSeconds >= 0.5, "시간 상한(1초) 전에 끊기면 안 됩니다");   // 위쪽 상한은 두지 않는다 — 부하가 큰 PC 에서는 타이머 콜백이 수십 초 밀린다(실측 25.7초)

        using var cts = new CancellationTokenSource();
        var run = LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options(), [photo], cache, async (_, _, ct) => { cts.Cancel(); await Task.Delay(Timeout.Infinite, ct); return true; }, FakeFfmpeg, cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    // ───────────── 4. ♻ 컷 캐시 키 — 깊이 출처 ─────────────

    [Fact]
    public void CutCacheKey_TagsTheModelSource_AndKeepsTheLegacyKeyForHeuristicAndSidecar()
    {
        var photo = Text("a.jpg", "photo-a");
        var cache = Path.Combine(_dir, "depth-maps");
        Directory.CreateDirectory(cache);
        var heuristic = DepthSidecarStore.CachePathFor(cache, photo)!;
        var model = DepthSidecarStore.ModelCachePathFor(cache, photo)!;
        File.WriteAllBytes(heuristic, TinyPng(5));
        File.WriteAllBytes(model, TinyPng(5));                                         // 내용이 같아도 출처가 다르면 다른 키
        var clip = Path.Combine(_dir, "photo_00.mp4");
        string[] args = ["-i", photo, "-filter_complex", "g", clip];
        var fp = PhotoStoryCutCache.SourceFingerprint(photo)!;
        var dfp = PhotoStoryCutCache.ContentFingerprint(heuristic)!;
        Assert.Equal(dfp, PhotoStoryCutCache.ContentFingerprint(model));

        var kHeuristic = PhotoStoryService.CutCacheKey(photo, heuristic, args, clip)!;
        var kModel = PhotoStoryService.CutCacheKey(photo, model, args, clip)!;
        Assert.Equal(PhotoStoryCutCache.ComputeKey(fp + "|depth:" + dfp, args, photo, clip), kHeuristic);                  // 종전 키 그대로(기존 캐시 유지)
        Assert.Equal(PhotoStoryCutCache.ComputeKey(fp + "|depth:" + dfp + "|src:model", args, photo, clip), kModel);
        Assert.NotEqual(kHeuristic, kModel);

        var before = File.GetLastWriteTimeUtc(model);
        File.WriteAllBytes(model, TinyPng(6));                                         // 모델 교체 = 깊이 맵 내용 변경 → 그 컷 키만 변경
        // 43차: 같은 크기 재기록이 같은 mtime 틱에 떨어지면 내용 지문 메모(경로|크기|mtime)가 이전 해시를 돌려준다(병렬 전수 1회 실패) — 실제 교체처럼 시각을 옮긴다
        File.SetLastWriteTimeUtc(model, before.AddSeconds(2));
        Assert.NotEqual(kModel, PhotoStoryService.CutCacheKey(photo, model, args, clip));
        Assert.Equal(kHeuristic, PhotoStoryService.CutCacheKey(photo, heuristic, args, clip));
        Assert.Equal(PhotoStoryCutCache.ComputeKey(fp, args, photo, clip), PhotoStoryService.CutCacheKey(photo, null, args, clip));   // 깊이 맵 없는 컷 = 불변
    }

    // ───────────── 5. 🧠 3레이어 그래프 · 종전 그래프 불변 ─────────────

    private static readonly StillMotionStyle Dual = new(true, false) { DualLayer = true };
    private const string Chain = "movie=filename=d.png,format=gray,scale=1920:1080";

    /// <summary>
    /// 35차에서 재 본 속도 후보(배경 1/2 해상도 줌/팬 · 스윕 회색조 생성)는 제품 인자 A/B 에서 이득이 잡음 범위라 채택하지 않았다 —
    /// 타원 · 2레이어 깊이 컷 그래프는 34차 문자열 그대로여야 한다(기존 컷 캐시 키 유지). 아래 문자열은 34차 그래프에서 옮긴 것.
    /// </summary>
    [Fact]
    public void EllipseAndTwoLayerDepthGraphs_StayByteIdenticalToThe34thPass()
    {
        var ellipse = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual)!;
        var depth = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual with { DepthMaskChain = Chain })!;
        const string bg = ":d=72:s=1920x1080:fps=24,gblur=sigma=1.2:steps=1,setsar=1,format=yuv420p[pdbo];[pdf]zoompan=z='";
        foreach (var g in new[] { ellipse, depth })
        {
            Assert.StartsWith("split=2[pdb][pdf];[pdb]zoompan=z='", g);
            Assert.Contains(bg, g);
            Assert.Equal(2, g.Split(":d=72:s=1920x1080:fps=24").Length - 1);           // 배경 · 전경 모두 풀해상도(종전)
            Assert.DoesNotContain("pdn", g);                                           // 중경 없음
            Assert.DoesNotContain("lut=y=", g);
        }
        Assert.EndsWith(":fps=24,setsar=1,format=yuva420p[pdfo];color=c=black:s=160x90:r=24:d=4,format=gray,geq=lum='" + MotionFilterCompiler.DualLayerMaskExpr(0.5, 0.5)
                      + "',scale=1920:1080:flags=bicubic[pdm];[pdfo][pdm]alphamerge[pdfa];[pdbo][pdfa]overlay=0:0:shortest=1,setsar=1,format=yuv420p", ellipse);
        Assert.Contains(":fps=24,setsar=1,format=yuva420p[pdfo];" + Chain + ",format=gray,zoompan=z='", depth);
        Assert.EndsWith(":d=72:s=160x90:fps=24,format=gray,gblur=sigma=0.8:steps=1,split=2[pdml][pdsl];[pdml]scale=1920:1080:flags=bicubic[pdm];"
                      + "[pdsl]format=yuv420p,geq=lum='" + MotionFilterCompiler.DepthSweepExpr(3) + "':cb=128:cr=128,scale=1920:1080:flags=bilinear[pdsw];"
                      + "[pdfo][pdm]alphamerge[pdfa];[pdbo][pdfa]overlay=0:0:shortest=1,setsar=1,format=yuv420p[pdc];"
                      + "[pdc][pdsw]blend=c0_mode=screen:c0_opacity=0.3" + MotionFilterCompiler.LumaOnlyChromaKeep + ":shortest=1,setsar=1,format=yuv420p", depth);
    }

    [Fact]
    public void ModelDepth_BuildsThreeLayers_WithBandMasksTrackedOnTheirOwnTrajectories()
    {
        var two = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual with { DepthMaskChain = Chain })!;
        var three = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual with { DepthMaskChain = Chain, DepthLayers = 3 })!;
        Assert.NotEqual(two, three);
        Assert.StartsWith("split=3[pdb][pdn][pdf];[pdb]zoompan=z='", three);
        Assert.Contains(")*(1+0.015*clip(on/71,0,1))':", three);                       // 중경 = 전경 추가 배율의 절반
        Assert.Contains(")*(1+0.03*clip(on/71,0,1))':", three);
        Assert.Equal(5, three.Split("zoompan=").Length - 1);                           // 배경 · 중경 · 전경 + 저해상도 마스크 2개
        Assert.Equal(3, three.Split(":d=72:s=1920x1080:fps=24").Length - 1);           // 풀해상도 = 배경 · 중경 · 전경
        Assert.Contains("[pdsl]format=yuv420p,geq=lum='" + MotionFilterCompiler.DepthSweepExpr(3) + "':cb=128:cr=128,scale=1920:1080:flags=bilinear[pdsw];", three);   // 스윕 = 전경 구간 마스크 × 띠
        Assert.Equal(2, three.Split(":d=72:s=160x90:fps=24,format=gray,lut=y='").Length - 1);
        Assert.Contains(Chain + ",format=gray,split=2[pdd1][pdd2];[pdd1]zoompan=z='", three);
        // 37차 — 구간 곡선이 선형 램프에서 S자(smoothstep)로 바뀜(구간 · 중점 그대로)
        Assert.Contains("lut=y='255*pow(clip((val-38)/51,0,1),2)*(3-2*clip((val-38)/51,0,1))',gblur=sigma=0.8:steps=1,scale=1920:1080:flags=bicubic[pdnm];[pdd2]zoompan=z='", three);
        // 39차 — 전경 구간 115..166 → 140..191(폭 그대로)
        Assert.Contains("lut=y='255*pow(clip((val-140)/51,0,1),2)*(3-2*clip((val-140)/51,0,1))',gblur=sigma=0.8:steps=1,split=2[pdml][pdsl];", three);
        Assert.Contains("[pdno][pdnm]alphamerge[pdna];[pdbo][pdna]overlay=0:0:shortest=1[pdc1];[pdfo][pdm]alphamerge[pdfa];[pdc1][pdfa]overlay=0:0:shortest=1,setsar=1,format=yuv420p[pdc];", three);
        Assert.EndsWith("[pdc][pdsw]blend=c0_mode=screen:c0_opacity=0.3" + MotionFilterCompiler.LumaOnlyChromaKeep + ":shortest=1,setsar=1,format=yuv420p", three);
        Assert.Empty(PhotoStoryAtmosphereLayers.FindSources(three));

        // 깊이 체인이 없거나 위험하면 레이어 수는 무시(타원 2레이어)
        var ellipse = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual)!;
        Assert.Equal(ellipse, MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual with { DepthLayers = 3 }));
        Assert.Equal(ellipse, MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual with { DepthLayers = 3, DepthMaskChain = "movie=filename=d.png[x];[x]null" }));
        Assert.Equal(two, MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual with { DepthMaskChain = Chain, DepthLayers = 2 }));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(38, 0)]
    [InlineData(63.5, 127.5)]
    [InlineData(89, 255)]
    [InlineData(255, 255)]
    public void DepthLayerAlpha_IsAClampedRamp_MatchingTheLutExpression(double depth, double expected)
    {
        Assert.Equal(expected, MotionFilterCompiler.DepthLayerAlpha(depth, MotionFilterCompiler.DepthMidLow, MotionFilterCompiler.DepthMidHigh), 9);
        // 37차 — 구간 끝 · 중점 값은 그대로, 구간 안 곡선만 S자
        Assert.Equal("255*pow(clip((val-38)/51,0,1),2)*(3-2*clip((val-38)/51,0,1))", MotionFilterCompiler.DepthLayerAlphaExpr(MotionFilterCompiler.DepthMidLow, MotionFilterCompiler.DepthMidHigh));
        Assert.Equal("255*pow(clip((val-140)/51,0,1),2)*(3-2*clip((val-140)/51,0,1))", MotionFilterCompiler.DepthLayerAlphaExpr(MotionFilterCompiler.DepthFgLow, MotionFilterCompiler.DepthFgHigh));
        Assert.True(MotionFilterCompiler.DepthMidHigh < MotionFilterCompiler.DepthFgLow);   // 중경이 다 찬 뒤 전경이 시작(세 레이어가 한 화소에서 동시에 섞이지 않는다)
        Assert.True(MotionFilterCompiler.DualLayerMidPush > 0 && MotionFilterCompiler.DualLayerMidPush < MotionFilterCompiler.DualLayerFgPush);
    }

    [Fact]
    public void StillClipArgs_PickThreeLayers_OnlyForTheModelSlot()
    {
        var photo = Text("a.jpg", "photo-a");
        var cache = Path.Combine(_dir, "depth-maps");
        Directory.CreateDirectory(cache);
        var heuristic = DepthSidecarStore.CachePathFor(cache, photo)!;
        var model = DepthSidecarStore.ModelCachePathFor(cache, photo)!;
        var sidecar = Path.Combine(_dir, "a.depth.png");
        foreach (var p in new[] { heuristic, model, sidecar }) File.WriteAllBytes(p, TinyPng());
        var look = new PhotoStoryLook(true, false, false, false) { DualLayer = true };
        string Graph(string? depthMap, string motion = "parallax")
        {
            var a = PhotoStoryComposer.BuildStillClipArgs(photo, motion, 2.0, 1280, 720, false, Path.Combine(_dir, "cut.mp4"), PhotoStoryRenderProfile.Master, fill: true, SubjectFocalPoint.Center, null, look, depthMap, CutEase.None)!;
            return a[Array.IndexOf(a, "-filter_complex") + 1];
        }
        Assert.Contains("split=3[pdb][pdn][pdf];", Graph(model));
        Assert.Contains("split=3[pdb][pdn][pdf];", Graph(model, "orbit"));
        Assert.Contains("split=2[pdb][pdf];", Graph(heuristic));
        Assert.DoesNotContain("pdn", Graph(heuristic));
        Assert.DoesNotContain("pdn", Graph(sidecar));
        Assert.DoesNotContain("pdn", Graph(null));
        Assert.DoesNotContain("pdb", Graph(model, "zoom_in"));                         // 2.5D 대상 모션이 아니면 깊이 맵 무시
    }
}

/// <summary>📸 35차 실 ffmpeg — 모델 우선 → 휴리스틱 폴백 파이프라인 · 3레이어/2레이어 컷이 실제로 렌더되는지(24fps · 프레임 수). <c>PFS_FFMPEG</c> 없으면 건너뜀.</summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryThirtyFifthPassRealFfmpegTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_35th_real_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryThirtyFifthPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static async Task<(int Code, string Err)> RunAsync(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        await o;
        return (p.ExitCode, await e);
    }

    private async Task<string> PhotoAsync(string ff, string name)
    {
        var photo = Path.Combine(_dir, name);
        var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x87a8d0:s=1600x600", "-f", "lavfi", "-i", "testsrc2=s=1600x600",
                                     "-filter_complex", "[0:v][1:v]vstack=inputs=2", "-frames:v", "1", "-q:v", "2", photo]);
        Assert.True(mk.Code == 0, mk.Err);
        return photo;
    }

    private static async Task<int> FrameCountAsync(string ff, string clip)
    {
        var count = await RunAsync(ff, ["-hide_banner", "-i", clip, "-map", "0:v:0", "-c", "copy", "-f", "null", "-"]);
        var m = System.Text.RegularExpressions.Regex.Matches(count.Err, @"frame=\s*(\d+)");
        Assert.True(m.Count > 0, count.Err);
        return int.Parse(m[^1].Groups[1].Value, Inv);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_Pipeline_FallsBackToHeuristic_AndAModelMapThenDrivesAThreeLayerCut()
    {
        if (Ffmpeg() is not { } ff) return;
        var photo = await PhotoAsync(ff, "IMG_0001.jpg");
        var cache = Path.Combine(_dir, "depth-maps");
        var py = Path.Combine(_dir, "python.exe");
        var script = Path.Combine(_dir, "runner.py");
        var onnx = Path.Combine(_dir, "model.onnx");
        foreach (var f in new[] { py, script, onnx }) File.WriteAllText(f, "stub");
        var options = new LocalDepthModelOptions(py, script, onnx) { OverlapInputPrep = false };   // 아래 가짜 러너는 호출 시점에 입력이 다 있다고 본다(종전 순서)

        // 1) 모델 미설정 = 휴리스틱만
        var none = await DepthMapPipeline.GenerateAllAsync(ff, null, [photo], cache, modelNoteKo: "깊이 모델 미설정");
        Assert.Equal(new DepthPipelineBatch(0, 1, 0, 0, "깊이 모델 미설정"), none);
        var heuristic = DepthSidecarStore.FindCached(cache, photo)!;
        Assert.NotNull(heuristic);

        // 2) 모델 실행 실패(가짜 python = 실행 파일 아님 → 기본 실행기 그대로) = 예외 없이 휴리스틱 유지 · 실패 0
        File.Delete(heuristic);
        var sw = Stopwatch.StartNew();
        var broken = await DepthMapPipeline.GenerateAllAsync(ff, options, [photo], cache);
        _output.WriteLine("model failure → heuristic fallback " + sw.Elapsed.TotalSeconds.ToString("0.00", Inv) + "s · note=" + broken.ModelNoteKo);
        Assert.Equal((0, 1, 0, 0), (broken.ModelGenerated, broken.HeuristicGenerated, broken.Existing, broken.Failed));
        Assert.NotEqual("", broken.ModelNoteKo);
        Assert.Null(DepthSidecarStore.FindCachedModel(cache, photo));
        Assert.Equal(DepthMapSource.Heuristic, DepthSidecarStore.SourceOf(new SidecarDepthMapProvider(cache).Find(photo)));

        // 3) 모델 성공(가짜 러너 = 실 ffmpeg 가 만든 모델 입력 PNG 를 회색조 512 로 줄여 '모델 출력'으로) = 모델 칸 · 휴리스틱 칸 보존 · 조회는 모델 우선
        DepthModelRunner fake = async (_, args, _) =>
        {
            foreach (var line in await File.ReadAllLinesAsync(args[2]))
            {
                var parts = line.Split('\t');
                Assert.True(DepthMapInspector.TryInspect(parts[0], out var input) && input.Width == 1036, "모델 입력 = ffmpeg 가 푼 RGB PNG(가로 ≤ 1036)");
                var r = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-i", parts[0], "-vf", "scale=512:-2,format=gray", "-frames:v", "1", "-update", "1", parts[1]]);
                Assert.True(r.Code == 0, r.Err);
            }
            return true;
        };
        var ok = await DepthMapPipeline.GenerateAllAsync(ff, options, [photo], cache, fake);
        Assert.Equal(new DepthPipelineBatch(1, 0, 0, 0, ""), ok);
        var model = DepthSidecarStore.FindCachedModel(cache, photo)!;
        Assert.NotNull(model);
        Assert.NotNull(DepthSidecarStore.FindCached(cache, photo));
        var found = await new SidecarDepthMapProvider(cache).TryGetDepthMapAsync(ff, photo, _dir, CancellationToken.None);
        Assert.Equal(model, found);
        Assert.Equal(new DepthPipelineBatch(0, 0, 1, 0, ""), await DepthMapPipeline.GenerateAllAsync(ff, options, [photo], cache, fake));   // 두 번째 = 전부 있음

        // 4) 모델 칸 깊이 맵 = 3레이어 컷 · 휴리스틱 칸 = 2레이어 컷 — 둘 다 ffmpeg 가 받아들이고 프레임 수 = 2초 × 24
        var look = new PhotoStoryLook(true, false, false, false) { DualLayer = true };
        foreach (var (map, layers, name) in new[] { (model, "split=3[pdb][pdn][pdf];", "cut3.mp4"), (heuristic, "split=2[pdb][pdf];", "cut2.mp4") })
        {
            if (!File.Exists(map)) Assert.NotNull(await HeuristicDepthMapGenerator.GenerateAsync(ff, photo, cache));
            var clip = Path.Combine(_dir, name);
            var args = PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 2.0, 1280, 720, false, clip, PhotoStoryRenderProfile.Master, fill: true, SubjectFocalPoint.Center, null, look, map, CutEase.Carry);
            Assert.NotNull(args);
            Assert.Contains(args!, a => a.Contains(layers, StringComparison.Ordinal));
            sw.Restart();
            var cut = await RunAsync(ff, args!);
            Assert.True(cut.Code == 0 && File.Exists(clip), cut.Err);
            _output.WriteLine(name + " " + sw.Elapsed.TotalSeconds.ToString("0.00", Inv) + "s");
            Assert.Equal(48, await FrameCountAsync(ff, clip));
        }
        // 타원 폴백 컷(배경 1/2 해상도)도 그대로 렌더
        var ellipseClip = Path.Combine(_dir, "cut_ellipse.mp4");
        var ellipseArgs = PhotoStoryComposer.BuildStillClipArgs(photo, "orbit", 2.0, 1280, 720, false, ellipseClip, PhotoStoryRenderProfile.Master, fill: true, SubjectFocalPoint.Center, null, look, null, CutEase.None)!;
        var ec = await RunAsync(ff, ellipseArgs);
        Assert.True(ec.Code == 0 && File.Exists(ellipseClip), ec.Err);
        Assert.Equal(48, await FrameCountAsync(ff, ellipseClip));
    }

    /// <summary>
    /// 🧪 opt-in 측정 하네스 — <c>PFS_MEASURE_DUMP_DIR</c> 폴더에 1080p 4초 패럴랙스 컷 3종(타원 · 휴리스틱 2레이어 · 모델 칸 3레이어)의 실제 ffmpeg 인자를 한 줄에 하나씩 써 둔다
    /// (<c>args_{ellipse|two|three}.txt</c> · 사진 = <c>PFS_MEASURE_PHOTO</c> 또는 합성 사진). 외부 스크립트가 이 인자로 종전 그래프와 CPU 시간 · 화질을 A/B 한다. 기본 꺼짐.
    /// </summary>
    [Fact]
    public async Task Measure_DumpDepthCutArgs()
    {
        var dump = Environment.GetEnvironmentVariable("PFS_MEASURE_DUMP_DIR");
        if (string.IsNullOrWhiteSpace(dump) || Ffmpeg() is not { } ff) return;   // opt-in
        Directory.CreateDirectory(dump);
        var photo = Environment.GetEnvironmentVariable("PFS_MEASURE_PHOTO") is { Length: > 0 } given && File.Exists(given) ? given : await PhotoAsync(ff, "measure.jpg");
        var cache = Path.Combine(dump, "depth-maps");
        var heuristic = await HeuristicDepthMapGenerator.GenerateAsync(ff, photo, cache, overwrite: true);
        Assert.NotNull(heuristic);
        var model = DepthSidecarStore.ModelCachePathFor(cache, photo)!;
        File.Copy(heuristic!, model, overwrite: true);   // 그래프 비용 측정용 — 모델 칸 이름만 빌린다(모델 출력 아님)
        var look = new PhotoStoryLook(true, false, false, false) { DualLayer = true };
        foreach (var (name, map) in new[] { ("ellipse", (string?)null), ("two", heuristic), ("three", model) })
        {
            var args = PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 4.0, 1920, 1080, false, Path.Combine(dump, "cut_" + name + ".mp4"), PhotoStoryRenderProfile.Master, fill: true, SubjectFocalPoint.Center, null, look, map, CutEase.Carry);
            Assert.NotNull(args);
            await File.WriteAllLinesAsync(Path.Combine(dump, "args_" + name + ".txt"), args!);
        }
        _output.WriteLine("dumped cut args → " + dump);
    }

    /// <summary>
    /// 🧰 opt-in 도구 — <c>PFS_DEPTH_GEN</c> 사진 폴더(하위 폴더 제외) → 깊이 맵 캐시에 일괄 생성: 로컬 깊이 모델(<c>PFS_DEPTH_PYTHON</c> · <c>PFS_DEPTH_SCRIPT</c> · <c>PFS_DEPTH_MODEL</c>) 우선,
    /// 미설정 · 실패 사진은 휴리스틱. 원본 폴더에는 쓰지 않는다. 실행: <c>scripts/make_depth_maps.ps1 -Folder &lt;사진 폴더&gt; [-Python … -Model …]</c>.
    /// </summary>
    [Fact]
    public async Task Tool_GenerateDepthMaps_ModelFirst()
    {
        var folder = Environment.GetEnvironmentVariable("PFS_DEPTH_GEN");
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || Ffmpeg() is not { } ff) return;   // opt-in
        var photos = Directory.GetFiles(folder)
            .Where(static f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .Where(static f => !f.Contains(".depth.", StringComparison.OrdinalIgnoreCase) && !f.Contains("_depth.", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        var before = Directory.GetFiles(folder).Length;
        var cache = DepthSidecarStore.DefaultDir();
        Assert.NotNull(cache);
        var options = LocalDepthModelOptions.FromEnvironment(out var why);
        var sw = Stopwatch.StartNew();
        var batch = await DepthMapPipeline.GenerateAllAsync(ff, options, photos, cache, modelNoteKo: why);
        int model = 0, heuristic = 0, sidecar = 0;
        var provider = new SidecarDepthMapProvider(cache);
        foreach (var p in photos)
        {
            switch (DepthSidecarStore.SourceOf(provider.Find(p)))
            {
                case DepthMapSource.Model: model++; break;
                case DepthMapSource.Heuristic: heuristic++; break;
                case DepthMapSource.Sidecar: sidecar++; break;
            }
        }
        _output.WriteLine("depth maps → " + cache + " · photos=" + photos.Length.ToString(Inv) + " · generated model=" + batch.ModelGenerated.ToString(Inv) + " heuristic=" + batch.HeuristicGenerated.ToString(Inv)
                        + " existing=" + batch.Existing.ToString(Inv) + " failed=" + batch.Failed.ToString(Inv) + " · in use model=" + model.ToString(Inv) + " heuristic=" + heuristic.ToString(Inv)
                        + " sidecar=" + sidecar.ToString(Inv) + (batch.ModelNoteKo.Length > 0 ? " · model note: " + batch.ModelNoteKo : "") + " · " + sw.Elapsed.TotalSeconds.ToString("0.00", Inv) + "s");
        Assert.Equal(0, batch.Failed);
        Assert.Equal(before, Directory.GetFiles(folder).Length);   // 원본 폴더 불변
        Assert.Equal(photos.Length, model + heuristic + sidecar);
    }
}
