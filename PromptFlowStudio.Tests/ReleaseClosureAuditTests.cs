using System.Text;
using System.Text.RegularExpressions;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Tests;

/// <summary>
/// Phase 4 · Step 4.4 릴리스 클로저 잠금 — 인스톨러/퍼블리시 번들 무결성 · FFmpeg 동봉 경로 정합 ·
/// 모바일 링크 공유 코드의 데스크톱 전용 네임스페이스 0 · 정상 종료 체크포인트 플러시 · 고아 임시 파일 회수.
/// </summary>
[Trait("Category", "FastUnit")]
public class ReleaseClosureAuditTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_closure_" + Guid.NewGuid().ToString("N"));

    public ReleaseClosureAuditTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ── A. 인스톨러 · 퍼블리시 번들 ──

    [Fact]
    public void DesktopCsproj_KeepsRuntimeAssets_AndExcludesDevOnlyGraphOutput()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "PromptFlowStudio", "PromptFlowStudio.csproj"));
        Assert.Contains("<Content Update=\"wwwroot\\**\" CopyToOutputDirectory=\"PreserveNewest\" CopyToPublishDirectory=\"PreserveNewest\" />", csproj);
        Assert.Contains("<None Update=\"appsettings.json\">", csproj);
        Assert.Contains("<CopyToPublishDirectory>PreserveNewest</CopyToPublishDirectory>", csproj);
        Assert.Contains("<Content Remove=\"graphify-out/**\" />", csproj);   // 개발 지식 그래프 → 퍼블리시/인스톨러 누수 차단
        Assert.Contains("<None Remove=\"graphify-out/**\" />", csproj);
        Assert.Contains("Tools\\PromptFlowKeyGen\\**\\*", csproj);            // 발급기(개인키) 배포 제외 유지
    }

    [Fact]
    public void AppVersion_CsprojMatchesReleaseScript_AndPreSignPinsIt()
    {
        var root = RepoRoot();
        var csproj = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "PromptFlowStudio.csproj"));
        var ps = File.ReadAllText(Path.Combine(root, "build_titan_release.ps1"));
        var app = Regex.Match(ps, @"\[string\]\$AppVersion\s*=\s*'([^']+)'");
        Assert.True(app.Success, "build_titan_release.ps1 의 $AppVersion 기본값을 찾을 수 없다");
        var v = app.Groups[1].Value;
        Assert.Contains("<Version>" + v + "</Version>", csproj);
        Assert.Contains("<AssemblyVersion>" + v + ".0</AssemblyVersion>", csproj);
        Assert.Contains("<FileVersion>" + v + ".0</FileVersion>", csproj);
        var verify = File.ReadAllText(Path.Combine(root, "scripts", "verify_release.ps1"));
        Assert.Contains("[string]$ExpectedVersion", verify);
        Assert.Contains("$pvCore -eq $ExpectedVersion", verify);   // -PreSign 은 형식만이 아니라 버전 일치까지 검증
    }

    [Fact]
    public void ReleaseScript_FailsFastOnMissingRuntimeAssets_OrLeakedDevArtifacts()
    {
        var ps = File.ReadAllText(Path.Combine(RepoRoot(), "build_titan_release.ps1"));
        Assert.Contains("'wwwroot\\index.html', 'wwwroot\\_pfs\\hud-theme.css', 'appsettings.json'", ps);
        Assert.Contains("'graphify-out', '.claude', 'obj'", ps);
        Assert.Contains("Remove-Item -LiteralPath $OutputDir -Recurse -Force", ps);   // 깨끗한 퍼블리시(이전 산출물 잔류 → 서명 대상 오염 방지)
        var guard = ps.IndexOf("개발 전용 산출물이 퍼블리시에 포함", StringComparison.Ordinal);
        var sign = ps.IndexOf("-ArgumentList @('--pfi1-sign'", StringComparison.Ordinal);
        Assert.True(guard > 0 && sign > guard, "자산/누수 가드는 매니페스트 서명 이전이어야 한다");
    }

    [Fact]
    public void SharedRcl_StaticAssetBase_MatchesDesktopIndexAndScriptGuard()
    {
        var root = RepoRoot();
        Assert.Contains("<StaticWebAssetBasePath>_pfs</StaticWebAssetBasePath>", File.ReadAllText(Path.Combine(root, "PromptFlowStudio.Shared", "PromptFlowStudio.Shared.csproj")));
        Assert.Contains("_pfs/hud-theme.css", File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "wwwroot", "index.html")));
        Assert.True(File.Exists(Path.Combine(root, "PromptFlowStudio.Shared", "wwwroot", "hud-theme.css")));
    }

    [Fact]
    public void FfmpegBundle_PublishRoot_IsAppRoot_AndLocatorFindsIt()
    {
        var root = RepoRoot();
        var bundle = File.ReadAllText(Path.Combine(root, "scripts", "bundle_ffmpeg.ps1"));
        Assert.Contains("$dst = Join-Path $PublishDir 'ffmpeg.exe'", bundle);
        var iss = File.ReadAllText(Path.Combine(root, "installer", "promptflow_studio.iss"));
        Assert.Contains("Source: \"{#PublishDir}\\ffmpeg.exe\"; DestDir: \"{app}\"", iss);

        // 설치 폴더 루트 ffmpeg.exe → 로컬 후보로 해석(시스템 PATH 폴백 미호출)
        var app = Path.Combine(_dir, "app");
        Directory.CreateDirectory(app);
        var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        File.WriteAllBytes(Path.Combine(app, exeName), new byte[] { 0x4D, 0x5A });
        var fallbackCalls = 0;
        var loc = FfmpegLocator.Locate(app, () => { fallbackCalls++; return null; });
        Assert.Equal(Path.GetFullPath(Path.Combine(app, exeName)), loc.Path);
        Assert.Equal(0, fallbackCalls);

        // tools\ffmpeg\bin 동봉본이 루트보다 우선
        var bin = Path.Combine(app, "tools", "ffmpeg", "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllBytes(Path.Combine(bin, exeName), new byte[] { 0x4D, 0x5A });
        Assert.Equal(Path.GetFullPath(Path.Combine(bin, exeName)), FfmpegLocator.Locate(app, () => null).Path);
    }

    [Fact]
    public void FfmpegLocator_Absent_FallsBackWithoutThrowing()
    {
        var loc = FfmpegLocator.Locate(Path.Combine(_dir, "empty"), () => null);
        Assert.Null(loc.Path);
    }

    [Fact]
    public void ReleaseScriptsAndInstaller_HaveNoDeveloperMachinePaths()
    {
        var root = RepoRoot();
        var files = new List<string> { Path.Combine(root, "build_titan_release.ps1"), Path.Combine(root, "installer", "promptflow_studio.iss"), Path.Combine(root, "PromptFlowStudio", "appsettings.json") };
        files.AddRange(Directory.GetFiles(Path.Combine(root, "scripts"), "*.ps1"));
        var devPath = new Regex(@"[A-Za-z]:[\\/]+(Users|Program[\\/]+PromptFlowStudio|Project)[\\/]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var hits = new List<string>();
        foreach (var f in files)
        {
            var lines = File.ReadAllLines(f);
            for (var i = 0; i < lines.Length; i++)
                if (devPath.IsMatch(lines[i])) hits.Add(Path.GetFileName(f) + ":" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        Assert.True(hits.Count == 0, "개발 PC 절대경로: " + string.Join(", ", hits));
    }

    // ── B. 모바일 링크 공유 코드 정적 컴파일 그래프 ──

    private static readonly string[] Phase1To4SharedFiles =
    {
        @"AI\PlutoStudioGuidance.cs", @"Render\MultiCutContinuity.cs", @"Render\TransientRetryPolicy.cs",
        @"Render\RenderQueueService.Checkpoint.cs", @"Render\RenderQueueService.Eta.cs", @"Ui\LoginBackgroundService.cs",
        @"Commercial\CommercialBrandService.cs", @"Gallery\GalleryMediaService.cs", @"AI\PlutoVideoLearningMemoryService.cs",
    };

    private static readonly Regex DesktopOnlyToken = new(
        @"\b(System\.Windows\.Forms|System\.Drawing|Microsoft\.Win32|Microsoft\.Web\.WebView2|Microsoft\.AspNetCore\.Components\.WebView\.WindowsForms|System\.Management|PromptFlowStudio\.ViewModels)\b",
        RegexOptions.CultureInvariant);

    [Fact]
    public void MobileCsproj_LinksAllServices_AndPhase1To4FilesAreInTheGraph()
    {
        var root = RepoRoot();
        var mobile = File.ReadAllText(Path.Combine(root, "PromptFlowStudio.Mobile", "PromptFlowStudio.Mobile.csproj"));
        Assert.Contains("<Compile Include=\"..\\PromptFlowStudio\\Services\\**\\*.cs\"", mobile);
        var removed = MobileRemovedCompiles(mobile);
        foreach (var rel in Phase1To4SharedFiles)
        {
            var full = Path.Combine(root, "PromptFlowStudio", "Services", rel);
            Assert.True(File.Exists(full), rel);
            Assert.DoesNotContain(full, removed, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void MobileLinkedServices_HaveZeroDesktopOnlyReferences_OutsideWindowsGuards()
    {
        var root = RepoRoot();
        var services = Path.Combine(root, "PromptFlowStudio", "Services");
        var removed = MobileRemovedCompiles(File.ReadAllText(Path.Combine(root, "PromptFlowStudio.Mobile", "PromptFlowStudio.Mobile.csproj")));
        var leaks = new List<string>();
        var scanned = 0;
        foreach (var f in Directory.EnumerateFiles(services, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(services, f);
            if (IsBuildOutput(rel) || removed.Contains(Path.GetFullPath(f))) continue;
            scanned++;
            var m = DesktopOnlyToken.Match(MobileVisibleCode(File.ReadAllText(f)));
            if (m.Success) leaks.Add(rel + " → " + m.Value);
        }
        Assert.True(scanned > 500, "스캔 모수 이상: " + scanned.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(leaks.Count == 0, "모바일 링크 파일의 데스크톱 전용 참조: " + string.Join("; ", leaks));
    }

    [Fact]
    public void MobileLinkedRazor_HasNoDesktopOnlyUsingsOrQualifiedTypes()
    {
        var root = RepoRoot();
        var comps = Path.Combine(root, "PromptFlowStudio", "Blazor", "Components");
        var leaks = new List<string>();
        foreach (var f in Directory.EnumerateFiles(comps, "*.razor", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFileName(f), "PublishModal.razor", StringComparison.OrdinalIgnoreCase)) continue;   // 모바일 RazorComponent Remove
            var m = DesktopOnlyToken.Match(File.ReadAllText(f));
            if (m.Success) leaks.Add(Path.GetRelativePath(comps, f) + " → " + m.Value);
        }
        Assert.True(leaks.Count == 0, string.Join("; ", leaks));
    }

    [Fact]
    public void MobileVisibleCode_DropsWindowsRegionsCommentsAndStrings()
    {
        var src = "using System;\n#if WINDOWS\nusing System.Drawing;\n#else\nvar ok = 1;\n#endif\n// System.Windows.Forms\nvar s = \"Microsoft.Win32\";\n#if ANDROID\nvar a = 2;\n#endif\n";
        var v = MobileVisibleCode(src);
        Assert.DoesNotMatch(DesktopOnlyToken, v);
        Assert.Contains("var ok = 1;", v);
        Assert.Contains("var a = 2;", v);
        Assert.Matches(DesktopOnlyToken, MobileVisibleCode("var b = new System.Drawing.Bitmap(1, 1);"));   // 가드 밖 누수는 검출
    }

    // ── C. 정상 종료 체크포인트 플러시 · 고아 임시 파일 ──

    [Fact]
    public async Task GracefulDispose_FlushesProcessingJobAsQueued_SoRestartRestoresPending_NotInterrupted()
    {
        var ck = Path.Combine(_dir, "ck", RenderQueueService.CheckpointFileName);
        var engine = new BlockingEngine();
        var q1 = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine);
        q1.EnableCheckpoint(ck);
        var a = new BatchRenderJob { Prompt = "cut A", Seed = 7 };
        q1.Enqueue(new[] { a });
        using var cts = new CancellationTokenSource();
        var run = q1.ProcessQueueAsync(cts.Token);
        await WaitUntil(() => a.Status == BatchJobStatus.Processing);

        q1.Dispose();   // 정상 종료 — 워커 완료를 기다리지 않고 즉시 디스크 확정
        var frozen = File.ReadAllText(ck);
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        File.WriteAllText(ck, frozen);   // 워커 후속 기록과 무관하게 Dispose 시점 스냅샷만으로 판정

        using var q2 = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(1, q2.EnableCheckpoint(ck));
        var r = q2.Snapshot().Single();
        Assert.Equal(a.JobId, r.JobId);
        Assert.Equal(BatchJobStatus.Pending, r.Status);
        Assert.False(r.WasInterrupted);
        Assert.Equal(0, q2.InterruptedCount);
    }

    [Fact]
    public void Dispose_IsIdempotent_AndWithoutCheckpointWritesNothing()
    {
        var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        q.Dispose();
        q.Dispose();
        Assert.Null(q.CheckpointPath);
    }

    [Fact]
    public void EnableCheckpoint_SweepsStaleTmpOrphan_AndKeepsCheckpoint()
    {
        var ck = Path.Combine(_dir, "ck2", RenderQueueService.CheckpointFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(ck)!);
        File.WriteAllText(ck + ".tmp", "{\"version\":1,\"jobs\":[");   // tmp 기록 ~ Move 사이 크래시 잔재
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        q.EnableCheckpoint(ck);
        Assert.False(File.Exists(ck + ".tmp"));
        Assert.False(RenderQueueService.SweepStaleCheckpointTemp(ck));   // 이후 재호출은 무동작
    }

    [Fact]
    public void StartupCacheClean_ReclaimsOldExportZipPart_ButKeepsFinishedZipAndFreshPart()
    {
        var media = Path.Combine(_dir, "media");
        var exports = Path.Combine(media, "exports");
        Directory.CreateDirectory(exports);
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var stalePart = Path.Combine(exports, "album_batch_20261130_010101.zip" + GalleryPartSuffix);
        var freshPart = Path.Combine(exports, "album_batch_20261201_115959.zip" + GalleryPartSuffix);
        var zip = Path.Combine(exports, "album_batch_20261130_000000.zip");
        foreach (var p in new[] { stalePart, freshPart, zip }) File.WriteAllBytes(p, new byte[16]);
        File.SetLastWriteTimeUtc(stalePart, now.AddHours(-3));
        File.SetLastWriteTimeUtc(freshPart, now.AddMinutes(-1));
        File.SetLastWriteTimeUtc(zip, now.AddDays(-30));

        var cleaner = new RenderCacheCleaner(() => new[] { media }, utcNow: () => now) { LimitBytesOverride = 1 };
        var rep = cleaner.Clean();
        Assert.False(File.Exists(stalePart));
        Assert.True(File.Exists(freshPart));   // 진행 중(10분 이내) 보호
        Assert.True(File.Exists(zip));         // 사용자 산출 ZIP 은 LRU 대상 아님
        Assert.Equal(1, rep.TempDeleted);
    }

    // ── helpers ──

    private static string GalleryPartSuffix => PromptFlowStudio.Services.Gallery.GalleryMediaService.PartSuffix;

    private static bool IsBuildOutput(string rel)
    {
        var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var p in parts) if (string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase) || string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static HashSet<string> MobileRemovedCompiles(string mobileCsproj)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mobileDir = Path.Combine(RepoRoot(), "PromptFlowStudio.Mobile");
        foreach (Match m in Regex.Matches(mobileCsproj, "<Compile Remove=\"([^\"]+)\"", RegexOptions.CultureInvariant))
            set.Add(Path.GetFullPath(Path.Combine(mobileDir, m.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar))));
        Assert.True(set.Count >= 4, "모바일 Compile Remove 파싱 실패");
        return set;
    }

    /// <summary>
    /// 모바일(WINDOWS 미정의) 컴파일러가 보는 코드 근사 — <c>#if WINDOWS</c> 구간 제거(#else 는 유지) · 그 외 조건은 보수적으로 양쪽 유지 ·
    /// 주석/문자열 리터럴 제거.
    /// </summary>
    internal static string MobileVisibleCode(string src)
    {
        var lines = src.Replace("\r\n", "\n").Split('\n');
        var stack = new Stack<(bool Active, bool WindowsOnly)>();
        var kept = new StringBuilder(src.Length);
        foreach (var raw in lines)
        {
            var t = raw.TrimStart();
            if (t.StartsWith("#if", StringComparison.Ordinal) && (t.Length == 3 || char.IsWhiteSpace(t[3])))
            {
                var expr = t.Substring(3).Trim();
                var winOnly = expr == "WINDOWS" || expr.StartsWith("WINDOWS &&", StringComparison.Ordinal);
                stack.Push((!winOnly, expr == "WINDOWS"));
                continue;
            }
            if (t.StartsWith("#elif", StringComparison.Ordinal)) { if (stack.Count > 0) { stack.Pop(); stack.Push((true, false)); } continue; }   // 보수적: 양쪽 유지
            if (t.StartsWith("#else", StringComparison.Ordinal))
            {
                if (stack.Count > 0) { var top = stack.Pop(); stack.Push((top.WindowsOnly ? !top.Active : true, false)); }
                continue;
            }
            if (t.StartsWith("#endif", StringComparison.Ordinal)) { if (stack.Count > 0) stack.Pop(); continue; }
            var active = true;
            foreach (var f in stack) if (!f.Active) { active = false; break; }
            if (active) kept.Append(raw).Append('\n');
        }
        return StripCommentsAndStrings(kept.ToString());
    }

    private static string StripCommentsAndStrings(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*') { var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal); i = end < 0 ? s.Length : end + 2; sb.Append(' '); continue; }
            if (c == '"' && i + 2 < s.Length && s[i + 1] == '"' && s[i + 2] == '"')
            {   // 원시 문자열 """ … """
                var end = s.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                i = end < 0 ? s.Length : end + 3; sb.Append("\"\""); continue;
            }
            if (c == '"')
            {
                var verbatim = i > 0 && (s[i - 1] == '@' || (s[i - 1] == '$' && i > 1 && s[i - 2] == '@'));
                i++;
                while (i < s.Length)
                {
                    if (verbatim) { if (s[i] == '"') { if (i + 1 < s.Length && s[i + 1] == '"') { i += 2; continue; } break; } }
                    else { if (s[i] == '\\') { i += 2; continue; } if (s[i] == '"' || s[i] == '\n') break; }
                    i++;
                }
                i++; sb.Append("\"\""); continue;
            }
            if (c == '\'' && i + 2 < s.Length)
            {
                var close = s[i + 1] == '\\' ? s.IndexOf('\'', i + 3) : (s[i + 2] == '\'' ? i + 2 : -1);
                if (close > 0 && close - i <= 8) { i = close + 1; sb.Append("' '"); continue; }
            }
            sb.Append(c); i++;
        }
        return sb.ToString();
    }

    private static async Task WaitUntil(Func<bool> cond, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("조건 대기 시간 초과");
            await Task.Delay(10);
        }
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }

    private sealed class BlockingEngine : IRenderExecutionEngine
    {
        public bool IsAvailable => true;
        public string EngineKind => "Cloud";
        public async Task<RenderExecutionResult> ExecuteAsync(BatchRenderJob job, IProgress<int> progress, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException(ct);
        }
    }
}
