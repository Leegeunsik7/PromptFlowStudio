using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.ViewModels;

/// <summary>
/// [PromptFlowStudio] 【📸 포토 스토리】 뷰모델 — 사진 카드(최대 20장) 일괄 등록 · 순서/길이/자막/모션 편집 · ✨ 스토리 리듬 자동 배치 ·
/// 💾 저장/📂 불러오기 · 초고속 FFmpeg 합성(<see cref="PhotoStoryService"/>) 실행/취소.
///   ⚠ <see cref="Changed"/> 는 호출 스레드(합성 중에는 백그라운드)에서 발생 — Blazor 구독부는 InvokeAsync(StateHasChanged)로 마샬링한다.
/// </summary>
public sealed class PhotoStoryViewModel : IDisposable
{
    private readonly PhotoStoryService _service;
    private readonly BuiltInBgmLibraryService _bgmLibrary;
    private readonly Func<CancellationToken, Task<TransitionSfxClip?>> _resolveSfx;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <param name="bgmLibrary">내장 로열티 프리 BGM 라이브러리. null = 기본 캐시 폴더.</param>
    /// <param name="resolveSfx">전환 효과음 확보(테스트 주입). null = Openverse CC0/PDM 캐시 → 로컬 Sfx 폴더.</param>
    public PhotoStoryViewModel(PhotoStoryService service, BuiltInBgmLibraryService? bgmLibrary = null, Func<CancellationToken, Task<TransitionSfxClip?>>? resolveSfx = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _bgmLibrary = bgmLibrary ?? new BuiltInBgmLibraryService();
        _resolveSfx = resolveSfx ?? (static ct => AudioSfxEngine.ResolveTransitionSfxAsync(OpenverseSfxProvider.Shared, ct: ct));
    }

    /// <summary>상태 변경 알림(카드 편집 · 진행률 · 완료).</summary>
    public event Action? Changed;

    public PhotoStoryProject Project { get; private set; } = new();
    public IReadOnlyList<PhotoStoryCard> Cards => Project.Cards;
    public int Count => Project.Cards.Count;
    public bool CanAddMore => Count < PhotoStoryComposer.MaxPhotos;

    public bool IsBusy { get; private set; }
    public string Status { get; private set; } = "";
    public bool StatusIsError { get; private set; }
    public string? LastOutputPath { get; private set; }
    public int ProgressDone { get; private set; }
    public int ProgressTotal { get; private set; }
    public string ProgressStage { get; private set; } = "";

    /// <summary>예상 완성 길이(초) — 휩 팬 겹침·아웃트로 반영.</summary>
    public double EstimatedSeconds => PhotoStoryComposer.EstimateSeconds(Project.Cards, Project.BrandOutro);

    /// <summary>휩 팬 전환 포인트 수(효과음이 들어갈 자리).</summary>
    public int WhipTransitionCount => PhotoStoryComposer.WhipCutIndices(Project.Cards).Length;

    public bool IsFfmpegAvailable => _service.IsFfmpegAvailable;

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStoryViewModel.Changed", ex); }   // 구독자 예외 격리
    }

    private void SetStatus(string text, bool error = false)
    {
        Status = text;
        StatusIsError = error;
    }

    /// <summary>사진 일괄 등록 — 상한(20장)·형식·중복 검증 결과를 상태 문구로 알린다. 반환 = 추가된 수.</summary>
    public int AddPhotos(IReadOnlyList<string>? paths)
    {
        if (IsBusy) return 0;
        var (added, over, rejected) = PhotoStoryComposer.AddPhotos(Project.Cards, paths);
        var inv = CultureInfo.InvariantCulture;
        var msg = added > 0 ? "📸 사진 " + added.ToString(inv) + "장 추가(총 " + Count.ToString(inv) + "/" + PhotoStoryComposer.MaxPhotos.ToString(inv) + "장)" : "추가된 사진이 없습니다";
        if (over > 0) msg += " · 최대 " + PhotoStoryComposer.MaxPhotos.ToString(inv) + "장 상한으로 " + over.ToString(inv) + "장 제외";
        if (rejected > 0) msg += " · 형식 불가/중복 " + rejected.ToString(inv) + "장 제외";
        SetStatus(msg, error: added == 0 && (over > 0 || rejected > 0));
        Raise();
        return added;
    }

    private bool InRange(int index) => index >= 0 && index < Project.Cards.Count;

    /// <summary>카드 순서 변경 — <paramref name="delta"/> −1 = 앞으로 · +1 = 뒤로.</summary>
    public bool Move(int index, int delta)
    {
        var to = index + delta;
        if (IsBusy || !InRange(index) || !InRange(to) || delta == 0) return false;
        (Project.Cards[index], Project.Cards[to]) = (Project.Cards[to], Project.Cards[index]);
        Raise();
        return true;
    }

    public bool Remove(int index)
    {
        if (IsBusy || !InRange(index)) return false;
        Project.Cards.RemoveAt(index);
        Raise();
        return true;
    }

    public void Clear()
    {
        if (IsBusy) return;
        Project.Cards.Clear();
        LastOutputPath = null;
        SetStatus("");
        Raise();
    }

    public void SetDuration(int index, double sec)
    {
        if (IsBusy || !InRange(index)) return;
        Project.Cards[index].DurationSec = PhotoStoryComposer.ClampDuration(sec);
        Raise();
    }

    public void SetCaption(int index, string? caption)
    {
        if (IsBusy || !InRange(index)) return;
        Project.Cards[index].Caption = PhotoStoryComposer.CleanCaption(caption);
        Raise();
    }

    public void SetMotion(int index, string? key)
    {
        if (IsBusy || !InRange(index)) return;
        Project.Cards[index].MotionKey = PhotoStoryComposer.NormalizeMotionKey(key);
        Raise();
    }

    /// <summary>✨ 스토리 리듬 자동 배치 — 모션·길이·전환 포인트를 한 번에 배분하고 효과음·아웃트로를 켠다.</summary>
    public bool AutoArrangeRhythm()
    {
        if (IsBusy || Count == 0) return false;
        var plan = PhotoStoryComposer.ArrangeRhythm(Count);
        PhotoStoryComposer.ApplyRhythm(Project.Cards, plan);
        Project.TransitionSfx = plan.TransitionSfx;
        Project.BrandOutro = plan.BrandOutro;
        var inv = CultureInfo.InvariantCulture;
        SetStatus("✨ 스토리 리듬 배치 완료 — 오프닝 → 전개(오빗·패럴랙스) → 휩 팬 전환 " + plan.WhipCutIndices.Length.ToString(inv) + "곳 → 엔딩 아웃트로 · 예상 "
                + EstimatedSeconds.ToString("0.0", inv) + "초");
        Raise();
        return true;
    }

    /// <summary>화면에서 프로젝트 옵션(BGM·세로·아웃트로 등)을 바꾼 뒤 호출 — 값 정리 + 알림.</summary>
    public void NotifyOptionsChanged()
    {
        Project.BgmVolumePct = StitchBgm.ClampVolume(Project.BgmVolumePct);
        Raise();
    }

    /// <summary>💾 스토리 저장(<c>*.photostory.json</c>).</summary>
    public bool Save(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        PhotoStoryComposer.Sanitize(Project);
        var ok = PhotoStoryComposer.SaveProject(Project, path);
        SetStatus(ok ? "💾 스토리 저장 완료 — " + Path.GetFileName(path) : "스토리를 저장하지 못했습니다 — 폴더 쓰기 권한을 확인하세요.", error: !ok);
        Raise();
        return ok;
    }

    /// <summary>📂 스토리 불러오기 — 실패 시 현재 구성 유지.</summary>
    public bool Load(string? path)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(path)) return false;
        var loaded = PhotoStoryComposer.LoadProject(path, out var error, out var dropped);
        if (loaded is null)
        {
            SetStatus("불러오기 실패 — " + (error ?? "알 수 없는 오류"), error: true);
            Raise();
            return false;
        }
        Project = loaded;
        LastOutputPath = null;
        var inv = CultureInfo.InvariantCulture;
        var missing = 0;
        for (var i = 0; i < loaded.Cards.Count; i++) if (!File.Exists(loaded.Cards[i].ImagePath)) missing++;
        var msg = "📂 스토리 불러오기 완료 — 사진 " + loaded.Cards.Count.ToString(inv) + "장";
        if (dropped > 0) msg += " · 최대 " + PhotoStoryComposer.MaxPhotos.ToString(inv) + "장 상한으로 " + dropped.ToString(inv) + "장 제외";
        if (missing > 0) msg += " · ⚠ 원본 사진 " + missing.ToString(inv) + "장을 찾을 수 없습니다";
        SetStatus(msg, error: missing > 0);
        Raise();
        return true;
    }

    /// <summary>기본 저장 폴더(스토리 구성 · 결과 영상 공용).</summary>
    public static string DefaultFolder => PhotoStoryComposer.DefaultOutputDir();

    /// <summary>BGM 확보 — none = null · local = 사용자 파일(검증) · 그 외 = 내장 로열티 프리 프리셋(없으면 합성 생성). 실패 사유는 튜플의 Skip.</summary>
    private async Task<(StitchBgm? Bgm, string? Skip)> ResolveBgmAsync(CancellationToken ct)
    {
        var id = Project.BgmId;
        if (string.IsNullOrWhiteSpace(id) || string.Equals(id, BuiltInBgmLibraryService.NoneId, StringComparison.OrdinalIgnoreCase)) return (null, null);
        if (string.Equals(id, BuiltInBgmLibraryService.LocalFileId, StringComparison.OrdinalIgnoreCase))
        {
            if (StitchBgm.Validate(Project.BgmPath) is { } why) return (null, why);
            return (new StitchBgm(Project.BgmPath!, Project.BgmVolumePct), null);
        }
        try
        {
            var path = await _bgmLibrary.EnsurePresetAsync(id, ct).ConfigureAwait(false);
            return path is null ? (null, "내장 BGM 을 준비하지 못했습니다") : (new StitchBgm(path, Project.BgmVolumePct), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Program.Log("PhotoStoryViewModel.Bgm", ex);
            return (null, "내장 BGM 을 준비하지 못했습니다");
        }
    }

    /// <summary>
    /// 🚀 합성 실행 — 이미 실행 중이면 무시(null). <paramref name="outputPath"/> null = 기본 폴더에 시각 기반 파일명.
    /// 예외를 던지지 않는다(취소·실패 모두 결과로 보고).
    /// </summary>
    public async Task<PhotoStoryResult?> RenderAsync(string? outputPath = null)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (IsBusy || _disposed) return null;
            if (PhotoStoryComposer.Validate(Project.Cards) is { } invalid)
            {
                SetStatus(invalid, error: true);
                Raise();
                return new PhotoStoryResult(false, null, invalid, Count, 0);
            }
            IsBusy = true;
            _cts = cts = new CancellationTokenSource();
        }
        ProgressDone = 0;
        ProgressTotal = Count;
        ProgressStage = "준비";
        LastOutputPath = null;
        SetStatus("🚀 포토 스토리 합성 시작…");
        Raise();

        PhotoStoryResult result;
        try
        {
            var ct = cts.Token;
            PhotoStoryComposer.Sanitize(Project);
            var output = string.IsNullOrWhiteSpace(outputPath) ? PhotoStoryComposer.BuildOutputPath(DefaultFolder, DateTime.Now) : outputPath!;
            var (bgm, bgmSkip) = await ResolveBgmAsync(ct).ConfigureAwait(false);
            TransitionSfxClip? sfx = null;
            if (Project.TransitionSfx && WhipTransitionCount > 0) sfx = await _resolveSfx(ct).ConfigureAwait(false);
            var progress = new InlineProgress(p =>
            {
                ProgressStage = p.Stage;
                ProgressDone = p.Done;
                ProgressTotal = p.Total;
                Raise();
            });
            result = await _service.RenderAsync(Project, output, bgm, sfx, progress, ct).ConfigureAwait(false);
            if (result.Ok && bgmSkip is not null) result = result with { Message = result.Message + " · BGM 생략(" + bgmSkip + ")" };
        }
        catch (OperationCanceledException) { result = new PhotoStoryResult(false, null, "취소됨", Count, 0); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Program.Log("PhotoStoryViewModel.Render", ex);
            result = new PhotoStoryResult(false, null, "포토 스토리 합성 실패: " + ex.Message, Count, 0);
        }
        finally
        {
            lock (_gate)
            {
                IsBusy = false;
                if (ReferenceEquals(_cts, cts)) _cts = null;
            }
            cts.Dispose();
        }
        LastOutputPath = result.Ok ? result.OutputPath : null;
        SetStatus(result.Message, error: !result.Ok);
        Raise();
        return result;
    }

    /// <summary>합성 취소 요청(실행 중이 아니면 무동작).</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            try { _cts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        Changed = null;
    }

    /// <summary>호출 스레드에서 곧바로 전달하는 진행률 수신기(<see cref="Progress{T}"/> 의 동기화 컨텍스트 게시 지연 없음).</summary>
    private sealed class InlineProgress(Action<PhotoStoryProgress> onReport) : IProgress<PhotoStoryProgress>
    {
        public void Report(PhotoStoryProgress value) => onReport(value);
    }
}
