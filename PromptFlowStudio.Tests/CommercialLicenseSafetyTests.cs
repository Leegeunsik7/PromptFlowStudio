using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>#46 Remotion 무의존성 · #52 Openverse CC0/PDM 전용 + 1초 폴백 + credits.md · #13 시네마틱 모션 5종.</summary>
[Trait("Category", "FastUnit")]
public class CommercialLicenseSafetyTests
{
    private const string Id1 = "11111111-1111-1111-1111-111111111111";
    private const string Id2 = "22222222-2222-2222-2222-222222222222";

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "PromptFlowStudio", "PromptFlowStudio.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("레포 루트");
    }

    private static bool Excluded(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Contains("/bin/", StringComparison.OrdinalIgnoreCase) || p.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/.claude/", StringComparison.OrdinalIgnoreCase) || p.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/publish/", StringComparison.OrdinalIgnoreCase) || p.Contains("/.git/", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> RepoFiles(string pattern)
    {
        foreach (var f in Directory.EnumerateFiles(RepoRoot(), pattern, SearchOption.AllDirectories))
            if (!Excluded(f)) yield return f;
    }

    // ───────────── #46 Remotion ─────────────

    [Fact]
    public void Remotion_NotReferenced_InAnyPackageManifest()
    {
        var checkedCount = 0;
        foreach (var pattern in new[] { "*.csproj", "*.props", "*.targets", "package.json", "package-lock.json", "packages.config" })
            foreach (var f in RepoFiles(pattern))
            {
                checkedCount++;
                Assert.False(File.ReadAllText(f).Contains("remotion", StringComparison.OrdinalIgnoreCase), "Remotion 의존성 발견: " + f);
            }
        Assert.True(checkedCount >= 5, "매니페스트 스캔 대상이 비정상적으로 적음: " + checkedCount);
    }

    [Fact]
    public void Remotion_NotImported_InSourceOrScripts()
    {
        var import = new Regex(@"@remotion/|['""]remotion['""]|\bRemotion\.(Player|Lambda|Renderer)\b", RegexOptions.CultureInvariant);
        var scanned = 0;
        foreach (var pattern in new[] { "*.cs", "*.razor", "*.js", "*.ts", "*.mjs" })
            foreach (var f in RepoFiles(pattern))
            {
                if (string.Equals(Path.GetFileName(f), nameof(CommercialLicenseSafetyTests) + ".cs", StringComparison.Ordinal)) continue; // 검사 패턴 자신
                scanned++;
                Assert.False(import.IsMatch(File.ReadAllText(f)), "Remotion import 발견: " + f);
            }
        Assert.True(scanned > 100, "소스 스캔 대상이 비정상적으로 적음: " + scanned);
    }

    [Fact]
    public void Remotion_LegacyNameHits_AreOnlyEmotionSubstrings_AndAuditCommentPinned()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "PromptFlowStudio", "Services", "LiveClipper", "LiveToShortsAutoClipperStudioRunner.cs"));
        Assert.Contains("[#46 라이선스 감사]", src);
        // 감사 주석 외의 'remotion' 일치는 전부 '...rEmotion...' 식별자 부분 일치여야 한다.
        foreach (Match m in Regex.Matches(src, "remotion", RegexOptions.IgnoreCase))
        {
            var lineStart = src.LastIndexOf('\n', m.Index) + 1;
            var line = src[lineStart..src.IndexOf('\n', m.Index)];
            if (line.TrimStart().StartsWith("///", StringComparison.Ordinal)) continue; // 감사 문서 주석
            Assert.Equal("Emotion", src.Substring(m.Index + 1, 7));
        }
    }

    // ───────────── #52 Openverse ─────────────

    private static string Result(string id, string license, string title = "Boom", string url = "https://cdn.example.org/a.mp3", string filetype = "mp3")
        => "{\"id\":\"" + id + "\",\"title\":\"" + title + "\",\"creator\":\"Alice\",\"license\":\"" + license + "\",\"license_version\":\"1.0\",\"url\":\"" + url
           + "\",\"foreign_landing_url\":\"https://freesound.example.org/s/" + id + "\",\"filetype\":\"" + filetype + "\"}";

    [Fact]
    public void Openverse_SearchUri_PinsCc0PdmLicense()
    {
        var u = OpenverseSfxProvider.BuildSearchUri("thunder sound effect&license=by-nc", 10).AbsoluteUri;
        Assert.StartsWith(OpenverseSfxProvider.Endpoint, u);
        Assert.Contains("&license=cc0,pdm&", u);
        Assert.Single(Regex.Matches(u, "license="));
        Assert.Equal("cc0,pdm", OpenverseSfxProvider.LicenseFilter);
    }

    [Theory]
    [InlineData("cc0", true)] [InlineData("PDM", true)] [InlineData(" pdm ", true)]
    [InlineData("by", false)] [InlineData("by-sa", false)] [InlineData("by-nc", false)] [InlineData("by-nd", false)]
    [InlineData("by-nc-sa", false)] [InlineData("by-nc-nd", false)] [InlineData("sampling+", false)] [InlineData("nc-sampling+", false)]
    [InlineData("", false)] [InlineData(null, false)]
    public void Openverse_LicenseWhitelist_OnlyCc0AndPdm(string? license, bool safe)
        => Assert.Equal(safe, OpenverseSfxProvider.IsCommercialSafeLicense(license));

    [Fact]
    public void Openverse_ParseAndFilter_DropsEveryNonCc0PdmResult()
    {
        var ids = new[] { "33333333-3333-3333-3333-333333333333", "44444444-4444-4444-4444-444444444444", "55555555-5555-5555-5555-555555555555", "66666666-6666-6666-6666-666666666666", "77777777-7777-7777-7777-777777777777" };
        var json = "{\"result_count\":8,\"results\":["
            + Result(ids[0], "by-nc") + "," + Result(ids[1], "by-nd") + "," + Result(ids[2], "by-sa") + "," + Result(ids[3], "by") + "," + Result(ids[4], "sampling+") + ","
            + Result(Id1, "cc0") + "," + Result(Id2, "pdm") + ","
            + Result("not-a-guid", "cc0") + "," + Result("88888888-8888-8888-8888-888888888888", "cc0", url: "http://insecure.example.org/a.mp3") + ","
            + Result("99999999-9999-9999-9999-999999999999", "cc0", url: "https://cdn.example.org/a.exe", filetype: "exe")
            + "]}";
        var list = OpenverseSfxProvider.ParseAndFilter(json);
        Assert.Equal(2, list.Count);
        Assert.Equal(Id1, list[0].Id); Assert.Equal("cc0", list[0].License);
        Assert.Equal(Id2, list[1].Id); Assert.Equal("pdm", list[1].License);
        foreach (var t in list) Assert.True(OpenverseSfxProvider.IsCommercialSafeLicense(t.License));

        Assert.Empty(OpenverseSfxProvider.ParseAndFilter("{not json"));
        Assert.Empty(OpenverseSfxProvider.ParseAndFilter("{\"results\":{}}"));
        Assert.Empty(OpenverseSfxProvider.ParseAndFilter(null));
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _f;
        public readonly List<string> Requests = new();
        public FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> f) => _f = f;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request.RequestUri!.ToString());
            return _f(request, ct);
        }
    }

    private sealed class FakeMuxer : IAudioMuxer
    {
        public readonly List<string> AudioPaths = new();
        public bool IsAvailable => true;
        public Task<AudioMuxResult> MuxAsync(string videoPath, string audioPath, string outputPath, CancellationToken ct = default)
        {
            AudioPaths.Add(audioPath);
            File.WriteAllBytes(outputPath, new byte[] { 1 });
            return Task.FromResult(new AudioMuxResult(true, true, outputPath, "ok"));
        }
    }

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "pfs_lic_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public async Task Openverse_SearchTimeout_FallsBackWithinOneSecondBudget()
    {
        var handler = new FakeHandler(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(10), ct); return new HttpResponseMessage(HttpStatusCode.OK); });
        var p = new OpenverseSfxProvider(new HttpClient(handler));
        var sw = Stopwatch.StartNew();
        var r = await p.SearchAsync("thunder sound effect");
        sw.Stop();
        Assert.Empty(r);
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500), "폴백 지연: " + sw.ElapsedMilliseconds + "ms");
        Assert.True(handler.Requests.Count >= 2, "재시도(지수 백오프) 미수행: " + handler.Requests.Count);
        foreach (var u in handler.Requests) Assert.Contains("license=cc0,pdm", u);
    }

    [Fact]
    public async Task Openverse_ServerErrors_RetryWithBackoff_ThenEmpty()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var p = new OpenverseSfxProvider(new HttpClient(handler)) { MaxAttempts = 3 };
        var sw = Stopwatch.StartNew();
        Assert.Empty(await p.SearchAsync("rain"));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task AutoFoley_OpenverseTimeout_FallsBackToLocal_Fast_NoCredits()
    {
        var dir = TempDir();
        try
        {
            var video = Path.Combine(dir, "clip.mp4");
            File.WriteAllBytes(video, new byte[] { 0 });
            var handler = new FakeHandler(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(10), ct); return new HttpResponseMessage(HttpStatusCode.OK); });
            var muxer = new FakeMuxer();
            var sw = Stopwatch.StartNew();
            var r = await AudioSfxEngine.AutoFoleyAsync(muxer, video, "violent storm with lightning", default,
                new OpenverseSfxProvider(new HttpClient(handler)), Path.Combine(dir, "cache"));
            sw.Stop();
            Assert.True(r.Ok);
            Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500), "폴백 지연: " + sw.ElapsedMilliseconds + "ms");
            foreach (var a in muxer.AudioPaths) Assert.DoesNotContain("openverse_", a); // 로컬 경로만 사용
            Assert.False(File.Exists(Path.Combine(dir, SfxCreditsWriter.FileName)));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task AutoFoley_OpenverseSuccess_WritesCreditsMd_InOutputFolder()
    {
        var dir = TempDir();
        try
        {
            var video = Path.Combine(dir, "clip.mp4");
            File.WriteAllBytes(video, new byte[] { 0 });
            var search = "{\"results\":[" + Result(Id2, "by-nc", title: "NC Thunder") + "," + Result(Id1, "cc0", title: "Free Thunder", url: "https://cdn.example.org/thunder.mp3") + "]}";
            var handler = new FakeHandler((req, _) =>
            {
                var resp = req.RequestUri!.Host == "api.openverse.org"
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(search, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x49, 0x44, 0x33, 1, 2, 3 }) };
                return Task.FromResult(resp);
            });
            var muxer = new FakeMuxer();
            var r = await AudioSfxEngine.AutoFoleyAsync(muxer, video, "violent storm with lightning", default,
                new OpenverseSfxProvider(new HttpClient(handler)), Path.Combine(dir, "cache"));
            Assert.True(r.Applied);
            Assert.Single(muxer.AudioPaths);
            Assert.Contains("openverse_" + Id1, muxer.AudioPaths[0]);
            Assert.Contains(handler.Requests, u => u.Contains("thunder.mp3", StringComparison.Ordinal));
            Assert.DoesNotContain(handler.Requests, u => u.Contains(Id2, StringComparison.Ordinal));

            var credits = Path.Combine(Path.GetDirectoryName(r.OutputPath)!, SfxCreditsWriter.FileName);
            Assert.True(File.Exists(credits));
            var md = File.ReadAllText(credits);
            Assert.Contains("Free Thunder", md);
            Assert.Contains("Alice", md);
            Assert.Contains("CC0", md);
            Assert.Contains("<https://freesound.example.org/s/" + Id1 + ">", md);
            Assert.DoesNotContain("NC Thunder", md);

            // 동일 음원 재기록은 중복 차단
            SfxCreditsWriter.Append(dir, new OpenverseSfxTrack(Id1, "Free Thunder", "Alice", "cc0", "1.0", "https://cdn.example.org/thunder.mp3", "https://freesound.example.org/s/" + Id1, "mp3"));
            Assert.Single(Regex.Matches(File.ReadAllText(credits), "Free Thunder"));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Credits_RejectsNonCc0PdmTrack_AndLabelsPdm()
    {
        var dir = TempDir();
        try
        {
            Assert.Null(SfxCreditsWriter.Append(dir, new OpenverseSfxTrack(Id1, "x", "y", "by-nc", "4.0", "https://a.org/a.mp3", "https://a.org/a", "mp3")));
            Assert.False(File.Exists(Path.Combine(dir, SfxCreditsWriter.FileName)));
            var p = SfxCreditsWriter.Append(dir, new OpenverseSfxTrack(Id2, "Bell | Ring", "Bob", "pdm", "1.0", "https://a.org/b.mp3", "https://a.org/b", "mp3"));
            Assert.NotNull(p);
            var md = File.ReadAllText(p!);
            Assert.Contains("PDM", md);
            Assert.Contains("Bell \\| Ring", md);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ───────────── #13 시네마틱 모션 5종 ─────────────

    [Fact]
    public void MotionPresets_FiveDefaults_WithSpecifiedDurations()
    {
        var all = StoryboardPresetService.DefaultMotionPresets;
        Assert.Equal(5, all.Count);
        Assert.Equal(new[] { "overshoot", "stagger", "orbit", "parallax", "whip_pan" }, new[] { all[0].Key, all[1].Key, all[2].Key, all[3].Key, all[4].Key });
        Assert.Equal(new[] { "오버슈트", "스태거", "오빗", "패럴랙스", "휩 팬" }, new[] { all[0].KoreanName, all[1].KoreanName, all[2].KoreanName, all[3].KoreanName, all[4].KoreanName });

        Assert.Equal(0.5, CinematicMotionPresets.Overshoot.DefaultDurationSec);
        Assert.Equal(0.07, CinematicMotionPresets.Stagger.MinDurationSec);
        Assert.Equal(0.16, CinematicMotionPresets.Stagger.MaxDurationSec);
        Assert.InRange(CinematicMotionPresets.Stagger.DefaultDurationSec, 0.07, 0.16);
        Assert.Equal(3.0, CinematicMotionPresets.Orbit.DefaultDurationSec);
        Assert.Equal(3.0, CinematicMotionPresets.Parallax.DefaultDurationSec);
        Assert.Equal(0.3, CinematicMotionPresets.WhipPan.DefaultDurationSec);
        Assert.Same(CinematicMotionPresets.WhipPan, CinematicMotionPresets.FindByKey("WHIP_PAN"));
        Assert.Null(CinematicMotionPresets.FindByKey("remotion"));
    }

    [Fact]
    public void MotionPresets_EasingCurves_Boundaries_AndCharacter()
    {
        foreach (var p in CinematicMotionPresets.All)
        {
            Assert.Equal(0, CinematicMotionPresets.Evaluate(p.Kind, 0), 9);
            Assert.Equal(1, CinematicMotionPresets.Evaluate(p.Kind, 1), 9);
            Assert.Equal(0, CinematicMotionPresets.Evaluate(p.Kind, -1), 9);
            Assert.Equal(1, CinematicMotionPresets.Evaluate(p.Kind, 2), 9);
            Assert.Equal(0, CinematicMotionPresets.Evaluate(p.Kind, double.NaN), 9);
        }
        // 오버슈트: 1을 넘었다가 안착
        var peak = 0.0;
        for (var i = 1; i < 100; i++) peak = Math.Max(peak, CinematicMotionPresets.Evaluate(CinematicMotionKind.Overshoot, i / 100.0));
        Assert.InRange(peak, 1.05, 1.15);
        // 오빗·패럴랙스·휩 팬: 중앙 대칭 0.5
        Assert.Equal(0.5, CinematicMotionPresets.Evaluate(CinematicMotionKind.Orbit, 0.5), 9);
        Assert.Equal(0.5, CinematicMotionPresets.Evaluate(CinematicMotionKind.Parallax, 0.5), 9);
        Assert.Equal(0.5, CinematicMotionPresets.Evaluate(CinematicMotionKind.WhipPan, 0.5), 9);
        // 휩 팬: 양 끝은 거의 정지(급가속 구간이 중앙에 집중)
        Assert.True(CinematicMotionPresets.Evaluate(CinematicMotionKind.WhipPan, 0.2) < 0.01);
        Assert.Equal(180, CinematicMotionPresets.OrbitAngleDeg(0.5), 9);
        Assert.Equal(0, CinematicMotionPresets.ParallaxOffset(0.7, 0, 100), 9);
        Assert.True(CinematicMotionPresets.ParallaxOffset(0.7, 1, 100) > CinematicMotionPresets.ParallaxOffset(0.7, 0.3, 100));
    }

    [Fact]
    public void MotionPresets_StaggerDelay_ClampedTo007_016()
    {
        Assert.Equal(0, CinematicMotionPresets.StaggerDelaySec(0, 0.1));
        Assert.Equal(0.3, CinematicMotionPresets.StaggerDelaySec(3, 0.1), 9);
        Assert.Equal(0.14, CinematicMotionPresets.StaggerDelaySec(2, 0.01), 9);
        Assert.Equal(0.32, CinematicMotionPresets.StaggerDelaySec(2, 1.0), 9);
        Assert.Equal(0.2, CinematicMotionPresets.StaggerDelaySec(2, double.NaN), 9);
    }

    [Fact]
    public void MotionPresets_Evaluate_IsZeroAlloc()
    {
        var sink = 0.0;
        for (var i = 0; i < 1000; i++) sink += CinematicMotionPresets.Evaluate((CinematicMotionKind)(i % 5), i / 1000.0);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++) sink += CinematicMotionPresets.Evaluate((CinematicMotionKind)(i % 5), i / 10_000.0);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(sink > 0);
    }
}
