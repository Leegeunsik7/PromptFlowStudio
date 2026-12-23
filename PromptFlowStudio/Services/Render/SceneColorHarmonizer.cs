using System.Globalization;
using System.Text;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🎨 장면 1개의 색조 통계(0.0~1.0 · 감마 인코딩 값 기준) — 평균 휘도(BT.709) · 휘도 표준편차(대비) · RGB 채널 평균 · 평균 채도(max−min).
/// </summary>
public readonly record struct SceneToneStats(double Luma, double Contrast, double R, double G, double B, double Saturation)
{
    /// <summary>사실상 무채색(흑백 사진 · 도면) — 색 편차·채도 보정 대상에서 제외.</summary>
    public bool IsNeutral => Saturation < SceneColorHarmonizer.NeutralSaturation;
}

/// <summary>
/// 🎨 장면 1개의 보정값 — <c>eq</c>(감마 · 대비 · 채도) + <c>colorbalance</c>(R/G/B 균일 이동 — 암부·중간·명부 공통). 1.0/0.0 = 그 항목 보정 없음.
/// </summary>
public readonly record struct SceneToneCorrection(double Gamma, double Contrast, double Saturation, double Red, double Green, double Blue)
{
    public static readonly SceneToneCorrection Identity = new(1, 1, 1, 0, 0, 0);
    public bool IsIdentity => Gamma == 1 && Contrast == 1 && Saturation == 1 && Red == 0 && Green == 0 && Blue == 0;
}

/// <summary>
/// 🎨 Pure BCL 다중 장면 색감·휘도 자동 통일 엔진 — 조명이 제각각인 사진(실내 · 야외 · 공장)이 이어질 때 화면이 튀지 않게 한다.
///   ① 각 컷을 FFmpeg 로 64×64 RGB 원시 프레임으로 줄여(디코딩만 위임) 평균 휘도 · 대비 · RGB 채널 편차 · 채도를 BCL 로 계산
///   ② 기준 톤 = 전체 컷의 '중앙값'(한두 장의 극단적인 컷이 기준을 끌고 가지 않는다)
///   ③ 각 컷을 기준 톤 쪽으로 <see cref="Strength"/> 만큼만 당기고(완전 일치가 아니라 '부드럽게'), 항목별 안전 상한으로 과보정을 막는다
///   ④ <c>eq=gamma:contrast:saturation</c> + 색 균형(<c>colorbalance</c> 세 톤 영역 균일과 비트 동일한 <c>lutrgb</c> 채널 이동) 필터 문자열로 컴파일(기준에 이미 가까운 컷은 null — 필터 없음)
/// </summary>
public static class SceneColorHarmonizer
{
    /// <summary>분석 프레임 한 변(px) — 64×64 평균이면 조명·색조 판정에 충분하다.</summary>
    public const int AnalysisSize = 64;
    public const string RgbSuffix = ".tone.rgb";
    /// <summary>🎬 동영상 컷 분석 프레임 시각(초) — 첫 프레임의 페이드 인/검은 화면을 피한다.</summary>
    public const double VideoSeekSec = 0.3;

    /// <summary>기준 톤 쪽으로 당기는 비율(0 = 보정 없음 · 1 = 완전 일치).</summary>
    public const double Strength = 0.6;
    /// <summary>🛡 과보정 방지 안전 상한 — 감마(밝기) 범위.</summary>
    public const double MinGamma = 0.80, MaxGamma = 1.25;
    /// <summary>🛡 대비 범위.</summary>
    public const double MinContrast = 0.92, MaxContrast = 1.10;
    /// <summary>🛡 채도 범위.</summary>
    public const double MinSaturation = 0.88, MaxSaturation = 1.15;
    /// <summary>🛡 색 균형 최대 이동량(<c>colorbalance</c> 값 · ±).</summary>
    public const double MaxBalance = 0.10;
    /// <summary>이보다 작은 보정은 생략(불감대) — 이미 기준에 가까운 컷을 건드리지 않는다.</summary>
    public const double GammaDeadZone = 0.02, ContrastDeadZone = 0.015, SaturationDeadZone = 0.02, BalanceDeadZone = 0.008;
    /// <summary>무채색 판정 채도.</summary>
    public const double NeutralSaturation = 0.03;
    /// <summary>
    /// <c>colorbalance</c> 환산 계수 — 세 톤 영역(암부 · 중간 · 명부)에 같은 값 v 를 걸면 채널 평균이 약 0.8·v 움직인다(FFmpeg 9.0.2 실측: 0.10 → +0.082).
    /// ⚠ 중간 톤(<c>rm/gm/bm</c>)만 걸면 일반 밝기의 화면은 거의 움직이지 않는다(필터 내부 밝기 = max+min 기준이라 '중간 톤'이 실제로는 어두운 영역) —
    /// 그래서 평균 색 편차 보정은 세 영역 전체에 균일하게 건다.
    /// </summary>
    public const double BalanceRangeScale = 0.8;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// FFmpeg RGB 원시 프레임 추출 인자 — <see cref="AnalysisSize"/>² · rgb24 · 1프레임. <paramref name="seekSec"/> &gt; 0 이면 그 시각의 프레임(동영상 컷).
    /// </summary>
    public static string[] BuildRgbExtractArgs(string mediaPath, string rgbPath, double seekSec = 0)
    {
        ArgumentNullException.ThrowIfNull(mediaPath);
        ArgumentNullException.ThrowIfNull(rgbPath);
        var size = AnalysisSize.ToString(Inv);
        var args = new List<string>(18) { "-y", "-hide_banner", "-loglevel", "error" };
        if (seekSec > 0 && double.IsFinite(seekSec)) { args.Add("-ss"); args.Add(seekSec.ToString("0.###", Inv)); }
        args.AddRange(["-i", mediaPath, "-frames:v", "1", "-vf", "scale=" + size + ":" + size + ":flags=area,format=rgb24", "-f", "rawvideo", "-pix_fmt", "rgb24", rgbPath]);
        return args.ToArray();
    }

    /// <summary>rgb24 원시 프레임(행 우선 · 3바이트/픽셀) → 색조 통계. 길이가 3의 배수가 아니거나 픽셀이 16개 미만이면 null.</summary>
    public static SceneToneStats? Measure(ReadOnlySpan<byte> rgb)
    {
        if (rgb.Length < 48 || rgb.Length % 3 != 0) return null;
        var px = rgb.Length / 3;
        long sr = 0, sg = 0, sb = 0, ssat = 0;
        double sy = 0, syy = 0;
        for (var i = 0; i < rgb.Length; i += 3)
        {
            int r = rgb[i], g = rgb[i + 1], b = rgb[i + 2];
            sr += r;
            sg += g;
            sb += b;
            var max = r > g ? (r > b ? r : b) : (g > b ? g : b);
            var min = r < g ? (r < b ? r : b) : (g < b ? g : b);
            ssat += max - min;
            var y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            sy += y;
            syy += y * y;
        }
        var meanY = sy / px;
        var variance = Math.Max(0, syy / px - meanY * meanY);
        return new SceneToneStats(meanY / 255.0, Math.Sqrt(variance) / 255.0, sr / (255.0 * px), sg / (255.0 * px), sb / (255.0 * px), ssat / (255.0 * px));
    }

    /// <summary>
    /// 기준 톤 — 측정된 컷들의 항목별 중앙값. 색 편차(R−Y · G−Y · B−Y)와 채도는 무채색 컷을 빼고 구한다(유채색 컷이 없으면 전체).
    /// 측정된 컷이 2장 미만이면 null(맞출 상대가 없다).
    /// </summary>
    public static SceneToneStats? Reference(IReadOnlyList<SceneToneStats?> scenes)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        var all = new List<SceneToneStats>(scenes.Count);
        var colored = new List<SceneToneStats>(scenes.Count);
        for (var i = 0; i < scenes.Count; i++)
        {
            if (scenes[i] is not { } s) continue;
            all.Add(s);
            if (!s.IsNeutral) colored.Add(s);
        }
        if (all.Count < 2) return null;
        var chroma = colored.Count > 0 ? colored : all;
        var buf = new double[all.Count];
        var luma = Median(all, buf, static s => s.Luma);
        var contrast = Median(all, buf, static s => s.Contrast);
        var cr = Median(chroma, buf, static s => s.R - s.Luma);
        var cg = Median(chroma, buf, static s => s.G - s.Luma);
        var cb = Median(chroma, buf, static s => s.B - s.Luma);
        var sat = Median(chroma, buf, static s => s.Saturation);
        return new SceneToneStats(luma, contrast, luma + cr, luma + cg, luma + cb, sat);
    }

    private static double Median(List<SceneToneStats> list, double[] buffer, Func<SceneToneStats, double> pick)
    {
        var n = list.Count;
        for (var i = 0; i < n; i++) buffer[i] = pick(list[i]);
        Array.Sort(buffer, 0, n);
        return (n & 1) == 1 ? buffer[n / 2] : (buffer[n / 2 - 1] + buffer[n / 2]) / 2;
    }

    /// <summary>
    /// 컷 1개의 보정값 — 기준 톤과의 차이를 <see cref="Strength"/> 만큼만 좁히고 안전 상한으로 자른다.
    ///   ▸ 감마: 평균 휘도 Y 를 목표 T = Y + (기준 − Y)·Strength 로 옮기는 값(<c>eq</c> 는 출력 = 입력^(1/gamma) → gamma = ln Y / ln T).
    ///   ▸ 대비·채도: 기준 대비 비율의 일부만 반영(대비는 절반 강도 — 계조 손실 방지).
    ///   ▸ 색 균형: 채널 편차(R−Y 등)가 기준보다 큰 만큼 반대로 민다. 무채색 컷은 채도·색 균형을 건드리지 않는다(흑백 사진에 색이 끼지 않게).
    /// </summary>
    public static SceneToneCorrection Correct(SceneToneStats scene, SceneToneStats reference)
    {
        var y = Math.Clamp(scene.Luma, 0.02, 0.98);
        var target = Math.Clamp(y + (reference.Luma - y) * Strength, 0.02, 0.98);
        var gamma = Math.Clamp(Math.Log(y) / Math.Log(target), MinGamma, MaxGamma);
        if (!double.IsFinite(gamma) || Math.Abs(gamma - 1) < GammaDeadZone) gamma = 1;

        double contrast = 1;
        if (scene.Contrast > 0.01 && reference.Contrast > 0.01)
        {
            contrast = Math.Clamp(1 + (reference.Contrast / scene.Contrast - 1) * Strength * 0.5, MinContrast, MaxContrast);
            if (Math.Abs(contrast - 1) < ContrastDeadZone) contrast = 1;
        }

        double sat = 1, red = 0, green = 0, blue = 0;
        if (!scene.IsNeutral)
        {
            if (reference.Saturation > NeutralSaturation)
            {
                sat = Math.Clamp(1 + (reference.Saturation / scene.Saturation - 1) * Strength, MinSaturation, MaxSaturation);
                if (Math.Abs(sat - 1) < SaturationDeadZone) sat = 1;
            }
            red = Balance((scene.R - scene.Luma) - (reference.R - reference.Luma));
            green = Balance((scene.G - scene.Luma) - (reference.G - reference.Luma));
            blue = Balance((scene.B - scene.Luma) - (reference.B - reference.Luma));
        }
        return new SceneToneCorrection(Round3(gamma), Round3(contrast), Round3(sat), red, green, blue);
    }

    private static double Balance(double deviation)
    {
        var v = Math.Clamp(-deviation * Strength / BalanceRangeScale, -MaxBalance, MaxBalance);
        return Math.Abs(v) < BalanceDeadZone ? 0 : Round3(v);
    }

    private static double Round3(double v) => Math.Round(v, 3, MidpointRounding.AwayFromZero);

    /// <summary>보정값 → FFmpeg 필터(<c>eq=…[,lutrgb=…]</c> — 색 균형은 <see cref="BuildBalanceShift"/>). 보정이 없으면 null.</summary>
    public static string? BuildFilter(SceneToneCorrection c)
    {
        if (c.IsIdentity) return null;
        var sb = new StringBuilder(96);
        if (c.Gamma != 1 || c.Contrast != 1 || c.Saturation != 1)
        {
            sb.Append("eq=");
            var n = 0;
            if (c.Gamma != 1) { sb.Append("gamma=").Append(c.Gamma.ToString("0.###", Inv)); n++; }
            if (c.Contrast != 1) { if (n++ > 0) sb.Append(':'); sb.Append("contrast=").Append(c.Contrast.ToString("0.###", Inv)); }
            if (c.Saturation != 1) { if (n > 0) sb.Append(':'); sb.Append("saturation=").Append(c.Saturation.ToString("0.###", Inv)); }
        }
        if (c.Red != 0 || c.Green != 0 || c.Blue != 0)
        {
            if (sb.Length > 0) sb.Append(',');
            sb.Append(BuildBalanceShift(c.Red, c.Green, c.Blue));
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    /// <summary>
    /// <c>colorbalance</c> 세 영역(s · m · h) 균일 값 v 의 실제 효과 = 채널별 정수 이동 <c>clip(x + round(0.7·v·maxval))</c>
    /// (톤 가중치 s+m+h 가 모든 밝기에서 합 1 · 내부 배율 0.7 — FFmpeg 9.0.2 전체 RGB 큐브 16.7M색 실측 · 채널 간 의존 0).
    /// </summary>
    public const decimal ColorBalanceShiftScale = 0.7m;

    /// <summary>
    /// ⚡ 8차 — 색 균형 이동을 <c>lutrgb</c>(채널별 1D 룩업 · 바이트 조회)로 컴파일. 종전 <c>colorbalance=rs=v:…:bh=v</c>(픽셀마다 부동소수 연산)와
    /// 출력 비트 동일(±0.100 전 201값 × rgb24 · yuv420p 왕복 + 커브 · 밴딩 제거 문맥 실측 · 컷 출력 PSNR ∞)하면서 컷 CPU(단일 스레드) 5.56 → 3.86초.
    /// 3D LUT(<c>lut3d</c> .cube 17/33 · 사면체)는 더 느리고(컷 CPU 동일~+8%) 보간 오차(PSNR 50.7dB)로 미채택. <c>colorchannelmixer</c> · <c>eq</c> 는 채널별 상수 이동을 표현할 수 없다.
    /// 식은 비트 깊이 무관(<c>maxval</c>) · 쉼표 없음(필터 그래프 이스케이프 불필요). 이동 0 채널은 생략(기본 = 항등).
    /// 🔬 9차 실측(미채택): 뒤따르는 <c>curves</c>(자연 스플라인 S곡선)를 FFmpeg 보간식 그대로 이 이동과 합성한 단일 <c>lutrgb</c>(채널당 4구간 3차식 · 절삭)는
    /// ±0.100 전 201값 × rgb24 · 컷 출력 PSNR ∞ 로 비트 동일하지만 컷 CPU 20.94 → 20.77초(5컷 합 · 5회 중앙값 · −0.8% = 잡음 범위) — 1D 표 조회는 이미 싸고,
    /// 색 구간 비용은 RGB 우회(yuv420p ↔ rgb24 자동 변환 2회)와 <c>vignette</c> 에 있다. <c>vignette</c> 를 YUV 로 옮기면 PSNR 39.3dB(비동일) · CPU 이득 없음.
    /// 정적 <c>eq</c>(대비 · 채도)는 YUV 휘도 · 색차 연산이라 RGB 채널별 표로 합칠 수 없다.
    /// </summary>
    public static string BuildBalanceShift(double red, double green, double blue)
    {
        var sb = new StringBuilder(64).Append("lutrgb");
        var n = 0;
        AppendShift(sb, 'r', red, ref n);
        AppendShift(sb, 'g', green, ref n);
        AppendShift(sb, 'b', blue, ref n);
        return sb.ToString();

        static void AppendShift(StringBuilder sb, char ch, double v, ref int n)
        {
            if (v == 0) return;
            var k = Math.Round((decimal)v, 3, MidpointRounding.AwayFromZero) * ColorBalanceShiftScale;   // 종전 문자열과 같은 3자리 값 기준
            sb.Append(n++ == 0 ? '=' : ':').Append(ch).Append("=val+round(").Append(k.ToString("0.####", Inv)).Append("*maxval)");
        }
    }

    /// <summary>
    /// 전체 컷 → 컷별 보정 필터(컷 순서 그대로 · 보정이 필요 없거나 측정 실패한 컷은 null). 측정된 컷이 2장 미만이면 전부 null.
    /// </summary>
    public static string?[] Harmonize(IReadOnlyList<SceneToneStats?> scenes)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        var filters = new string?[scenes.Count];
        if (Reference(scenes) is not { } reference) return filters;
        for (var i = 0; i < scenes.Count; i++)
            if (scenes[i] is { } s) filters[i] = BuildFilter(Correct(s, reference));
        return filters;
    }

    /// <summary>🎨 29차 — 이웃 컷 휘도 단차 알림 하한(0~1 평균 휘도 차) — 색감 통일 뒤에도 이만큼 남으면 감마 상한에 걸린 컷(실내 ↔ 한낮 야외 등).</summary>
    public const double LumaStepNotice = 0.18;

    /// <summary>
    /// 🎨 29차 — 색감 통일을 적용한 뒤 예상되는 이웃 컷 평균 휘도 단차의 최댓값(순수 계산 · 필터 · 캐시 키 불변 — 진단 전용).
    /// 컷별 보정 후 휘도 = <c>Y^(1/gamma)</c>(<see cref="Correct"/> 의 감마 · 기준 톤이 없으면 원본 휘도). 측정 실패 컷을 사이에 둔 쌍은 건너뛴다.
    /// 반환: (단차, 앞 컷 번호 1부터) — 비교할 쌍이 없으면 (0, 0).
    /// </summary>
    public static (double Step, int Index) MaxAdjacentLumaStep(IReadOnlyList<SceneToneStats?> scenes)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        var reference = Reference(scenes);
        double best = 0, prev = double.NaN;
        var at = 0;
        for (var i = 0; i < scenes.Count; i++)
        {
            if (scenes[i] is not { } s) { prev = double.NaN; continue; }
            var y = Math.Clamp(s.Luma, 0.02, 0.98);
            if (reference is { } r) y = Math.Pow(y, 1 / Correct(s, r).Gamma);
            if (!double.IsNaN(prev) && Math.Abs(y - prev) > best) { best = Math.Abs(y - prev); at = i; }   // i = 뒤 컷의 0부터 번호 = 앞 컷의 1부터 번호
            prev = y;
        }
        return (Math.Round(best, 3, MidpointRounding.AwayFromZero), at);
    }

    /// <summary>판정 구간 여유 — 부동소수 오차(≈1e-16)보다 충분히 크고 보정값 3자리 반올림보다 충분히 작다.</summary>
    private const double BoundEps = 1e-9;

    /// <summary>
    /// 🔮 13차 — 컷 1개(<paramref name="unknown"/>)의 색조 통계를 아직 모를 때(내용이 바뀐 소스 · 분석 전) 나머지 컷의 보정 필터가 그 값과 무관하게 정해지는지 판정한다.
    ///   ▸ 모르는 컷의 값이 무엇이든(분석 실패 = null 포함) 기준 톤의 항목별 중앙값은 알려진 값의 이웃 순서 통계 구간 안에 있다 → 구간 양 끝(± <see cref="BoundEps"/>)에서
    ///     <see cref="Correct"/> 결과가 같고, 대비 · 채도 적용 문턱(0.01 · <see cref="NeutralSaturation"/>)을 구간이 가로지르지 않으면(보정 함수가 항목별 단조) 구간 전체에서 같다.
    ///   ▸ 확정된 컷만 <paramref name="determined"/>[i] = true · 필터 값(null = 보정 없음). 모르는 컷 · 확정 불가 컷 = false(호출자는 재렌더로 센다 — 과대 예측 없음).
    /// </summary>
    public static string?[] HarmonizeWithOneUnknown(IReadOnlyList<SceneToneStats?> scenes, int unknown, bool[] determined)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        ArgumentNullException.ThrowIfNull(determined);
        var n = scenes.Count;
        if ((uint)unknown >= (uint)n) throw new ArgumentOutOfRangeException(nameof(unknown));
        if (determined.Length < n) throw new ArgumentException("판정 배열이 컷 수보다 짧다", nameof(determined));
        Array.Clear(determined, 0, n);
        var filters = new string?[n];
        var all = new List<SceneToneStats>(n);
        var colored = new List<SceneToneStats>(n);
        for (var i = 0; i < n; i++)
        {
            if (i == unknown || scenes[i] is not { } s) continue;
            all.Add(s);
            if (!s.IsNeutral) colored.Add(s);
        }
        // 측정 없는 알려진 컷 = 기준과 무관하게 보정 없음(Harmonize 와 같은 규칙)
        for (var i = 0; i < n; i++) if (i != unknown && scenes[i] is null) determined[i] = true;
        if (all.Count < 2) return filters;     // 측정 0장 = 측정된 컷 없음 · 1장 = 모르는 값 유무로 기준 생성 여부가 갈려 확정 불가

        var buf = new double[n];
        var (lumaLo, lumaHi) = MedianBounds(all, buf, static s => s.Luma);
        var (conLo, conHi) = MedianBounds(all, buf, static s => s.Contrast);
        var chromaKnown = colored.Count >= 2;   // 유채색 1장 이하 = 모르는 컷이 유채색이면 색 기준이 그 값 쪽으로 끌려간다
        double crLo = 0, crHi = 0, cgLo = 0, cgHi = 0, cbLo = 0, cbHi = 0, satLo = 0, satHi = 0;
        if (chromaKnown)
        {
            (crLo, crHi) = MedianBounds(colored, buf, static s => s.R - s.Luma);
            (cgLo, cgHi) = MedianBounds(colored, buf, static s => s.G - s.Luma);
            (cbLo, cbHi) = MedianBounds(colored, buf, static s => s.B - s.Luma);
            (satLo, satHi) = MedianBounds(colored, buf, static s => s.Saturation);
        }
        double lL = lumaLo - BoundEps, lH = lumaHi + BoundEps;
        var lo = new SceneToneStats(lL, conLo - BoundEps, lL + (crLo - BoundEps), lL + (cgLo - BoundEps), lL + (cbLo - BoundEps), satLo - BoundEps);
        var hi = new SceneToneStats(lH, conHi + BoundEps, lH + (crHi + BoundEps), lH + (cgHi + BoundEps), lH + (cbHi + BoundEps), satHi + BoundEps);
        var contrastStraddles = !(lo.Contrast > 0.01 || hi.Contrast <= 0.01);
        var satStraddles = !(lo.Saturation > NeutralSaturation || hi.Saturation <= NeutralSaturation);

        for (var i = 0; i < n; i++)
        {
            if (i == unknown || scenes[i] is not { } s) continue;
            if (!s.IsNeutral && (!chromaKnown || satStraddles)) continue;   // 유채색 컷의 채도 · 색 균형이 미지 값에 달림
            if (s.Contrast > 0.01 && contrastStraddles) continue;          // 대비 문턱을 가로지르면 단조성이 깨진다
            var a = Correct(s, lo);
            if (a != Correct(s, hi)) continue;
            filters[i] = BuildFilter(a);
            determined[i] = true;
        }
        return filters;
    }

    /// <summary>
    /// 알려진 값 c개 + 모르는 값 1개(없을 수도 있음)의 중앙값이 놓일 수 있는 구간 — <see cref="Median"/> 과 같은 식(정렬 후 가운데 · 짝수면 두 값 평균).
    /// c 짝수(2m): [y(m−1), y(m)] · c 홀수(2m+1): [(y(m−1)+y(m))/2, (y(m)+y(m+1))/2] (0부터 센 순서 통계). c ≥ 2.
    /// </summary>
    private static (double Lo, double Hi) MedianBounds(List<SceneToneStats> list, double[] buffer, Func<SceneToneStats, double> pick)
    {
        var c = list.Count;
        for (var i = 0; i < c; i++) buffer[i] = pick(list[i]);
        Array.Sort(buffer, 0, c);
        var m = c / 2;
        return (c & 1) == 0 ? (buffer[m - 1], buffer[m]) : ((buffer[m - 1] + buffer[m]) / 2, (buffer[m] + buffer[m + 1]) / 2);
    }

    /// <summary>
    /// 미디어 파일(사진 · 동영상) → 색조 통계. FFmpeg 로 RGB 프레임을 <paramref name="tempDir"/> 에 뽑아 <see cref="Measure"/> 에 넘긴다.
    /// 실패는 null(그 컷은 보정 없음). 임시 파일은 항상 삭제. 취소만 전파.
    /// </summary>
    public static async Task<SceneToneStats?> AnalyzeFileAsync(string ffmpeg, string mediaPath, string? tempDir = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath)) return null;
        var raw = Path.Combine(string.IsNullOrEmpty(tempDir) ? Path.GetTempPath() : tempDir, "pfs_" + Guid.NewGuid().ToString("N") + RgbSuffix);
        try
        {
            var full = Path.GetFullPath(mediaPath);
            var video = PhotoStoryComposer.IsSupportedVideo(full);
            var r = await ProcessRunner.RunAsync(ffmpeg, BuildRgbExtractArgs(full, raw, video ? VideoSeekSec : 0), ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false);
            if (video && (!r.Ok || !File.Exists(raw) || new FileInfo(raw).Length == 0))   // 0.3초보다 짧은 영상 → 첫 프레임
                r = await ProcessRunner.RunAsync(ffmpeg, BuildRgbExtractArgs(full, raw, 0), ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false);
            if (!r.Ok || !File.Exists(raw)) return null;
            var bytes = await File.ReadAllBytesAsync(raw, ct).ConfigureAwait(false);
            return bytes.Length == AnalysisSize * AnalysisSize * 3 ? Measure(bytes) : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("SceneColorHarmonizer.Analyze", ex);
            return null;
        }
        finally
        {
            try { if (File.Exists(raw)) File.Delete(raw); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
