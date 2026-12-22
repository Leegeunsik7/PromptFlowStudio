using System.Globalization;
using System.Text;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🏁 브랜드 엔딩 아웃트로 카드 설정 — 로고 이미지(선택) 중앙 · 하단 기업명/슬로건(선택). 셋 다 비면 사용 불가.
/// </summary>
public sealed record BrandOutro(string? LogoPath, string? Company, string? Slogan)
{
    /// <summary>아웃트로 길이(초).</summary>
    public const double DurationSec = 1.5;
    /// <summary>페이드 인/아웃 길이(초).</summary>
    public const double FadeSec = 0.35;
    /// <summary>카드 배경 — 다크 네이비.</summary>
    public const string BackgroundColor = "0x0B1A33";
    /// <summary>문구 최대 길이(자) — 1줄 카드.</summary>
    public const int MaxTextLength = 60;

    /// <summary>로고가 실제 존재하거나 문구가 하나라도 있으면 합성 가능.</summary>
    public bool IsUsable(Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        return HasLogo(fileExists) || CleanText(Company) is not null || CleanText(Slogan) is not null;
    }

    public bool HasLogo(Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(LogoPath)) return false;
        try { return fileExists(LogoPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>로고 이미지 최대 크기(바이트) — 초과는 손상/오지정으로 보고 사전 차단.</summary>
    public const long MaxLogoBytes = 32L * 1024 * 1024;
    /// <summary>로고 PNG 가로·세로 상한(px).</summary>
    public const int MaxLogoDimension = 16384;
    /// <summary>헤더 검사에 읽는 앞부분 길이(PNG 시그니처 8 + IHDR 청크 25).</summary>
    public const int LogoHeadBytes = 33;
    /// <summary>헤더 검사에 읽는 끝부분 길이(PNG IEND 청크 12).</summary>
    public const int LogoTailBytes = 12;

    /// <summary>
    /// 🧯 로고 이미지 검사 — 앞 33바이트 · 끝 12바이트 헤더 검사 후, PNG 는 18차 본문 검사(<see cref="IsPngBodyValid"/>)까지 · JPEG/BMP 는 19차 구조 검사
    /// (<see cref="IsJpegStructureValid"/> · <see cref="IsBmpStructureValid"/>)까지 — 파일은 1회만 연다. 손상 로고는 ffmpeg <c>-loop 1</c> 입력이 끝나지 않아
    /// 아웃트로 합성이 멈추므로(17차 실측: 텍스트·시그니처만·잘림·IDAT 손상 PNG 전부 무한 대기) 합성 전에 차단한다. 읽기 실패 = 무효.
    /// </summary>
    public static bool IsLogoFileValid(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
            var length = fs.Length;
            if (length < LogoHeadBytes || length > MaxLogoBytes) return false;
            Span<byte> head = stackalloc byte[LogoHeadBytes];
            fs.ReadExactly(head);
            if (head[0] == 0x89)
            {
                // ⚡ 19차 — PNG 는 본문 검사가 어차피 전체를 읽으므로 한 번만 순차로 읽는다(종전: 앞 · 끝 읽은 뒤 처음으로 되감아 전체 재읽기)
                var all = new byte[length];     // 핫패스 아님 — 렌더 1회당 1번 · 상한 MaxLogoBytes
                head.CopyTo(all);
                fs.ReadExactly(all.AsSpan(LogoHeadBytes));
                return IsLogoHeaderValid(head, all.AsSpan((int)(length - LogoTailBytes)), length) && IsPngBodyValid(all);
            }
            Span<byte> tail = stackalloc byte[LogoTailBytes];
            var isJpeg = head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF;
            var isBmp = head[0] == (byte)'B' && head[1] == (byte)'M';
            var isGif = IsGifSignature(head);
            var isWebp = head.StartsWith("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8);
            if (isJpeg || isBmp || isGif || isWebp)
            {
                // 🧯 19차 — JPEG·BMP 는 앞부분 창(≤ LogoScanWindowBytes) 1회 순차 읽기로 구조까지 검사(본문 쓰레기 → ffmpeg -loop 1 무한 대기 실측)
                // 🧯 20차 — GIF(첫 이미지까지 블록 체인) · WEBP(VP8 키프레임 헤더 · 파티션) 도 같은 창으로(ffmpeg 가 프레임 0장 = 무한 대기 실측)
                var win = new byte[(int)Math.Min(length, isBmp ? BmpHeaderWindowBytes : LogoScanWindowBytes)];   // BMP 는 헤더(≤ 138B)만
                head.CopyTo(win);
                fs.ReadExactly(win.AsSpan(LogoHeadBytes));
                if (win.Length == length) win.AsSpan(win.Length - LogoTailBytes).CopyTo(tail);
                else { fs.Seek(length - LogoTailBytes, SeekOrigin.Begin); fs.ReadExactly(tail); }
                if (!IsLogoHeaderValid(head, tail, length)) return false;
                if (isJpeg) return IsJpegStructureValid(win, length);
                if (isBmp) return IsBmpStructureValid(win, length);
                return isGif ? IsGifStructureValid(win, length) : IsWebpStructureValid(win, length);
            }
            fs.Seek(length - LogoTailBytes, SeekOrigin.Begin);
            fs.ReadExactly(tail);
            return IsLogoHeaderValid(head, tail, length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// 로고 헤더 판정(순수 함수) — PNG: 시그니처 + IHDR(길이 13 · 0 &lt; 가로·세로 ≤ <see cref="MaxLogoDimension"/> · 비트 깊이/색 형식 유효) + 끝 IEND.
    /// JPEG: SOI(FF D8 FF) + 끝 12바이트 안 EOI(FF D9). WEBP: RIFF…WEBP + 선언 크기 ≤ 파일. GIF: GIF87a/89a + 끝 0x3B. BMP: BM + 선언 크기 ≤ 파일.
    /// </summary>
    public static bool IsLogoHeaderValid(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, long length)
    {
        if (head.Length < LogoHeadBytes || tail.Length < LogoTailBytes || length < LogoHeadBytes || length > MaxLogoBytes) return false;
        ReadOnlySpan<byte> pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (head.StartsWith(pngSig))
        {
            ReadOnlySpan<byte> ihdr = [0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
            if (!head.Slice(8, 8).SequenceEqual(ihdr)) return false;
            var w = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head.Slice(16, 4));
            var h = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head.Slice(20, 4));
            if (w == 0 || h == 0 || w > MaxLogoDimension || h > MaxLogoDimension) return false;
            var depth = head[24];
            var color = head[25];
            if (depth is not (1 or 2 or 4 or 8 or 16) || color is not (0 or 2 or 3 or 4 or 6)) return false;
            ReadOnlySpan<byte> iend = [0x00, 0x00, 0x00, 0x00, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
            return tail[^LogoTailBytes..].SequenceEqual(iend);
        }
        if (head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
        {
            ReadOnlySpan<byte> eoi = [0xFF, 0xD9];
            return tail.IndexOf(eoi) >= 0;
        }
        if (head.StartsWith("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            var riff = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(4, 4));
            return riff >= 4 && riff + 8L <= length;
        }
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
            return tail[^1] == 0x3B;
        if (head[0] == (byte)'B' && head[1] == (byte)'M')
        {
            var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(2, 4));
            return size > LogoHeadBytes && size <= length;
        }
        return false;
    }

    /// <summary>JPEG·BMP 구조 검사에 읽는 앞부분 창 상한(바이트) — 창 밖까지 가야 판정되는 파일은 종전대로 통과(오탐 0 우선).</summary>
    public const int LogoScanWindowBytes = 256 * 1024;
    /// <summary>BMP 구조 검사에 읽는 앞부분(바이트) — 파일 헤더 14 + 최대 DIB 헤더(BITMAPV5) 124.</summary>
    public const int BmpHeaderWindowBytes = 14 + 124;

    /// <summary>
    /// 🧯 19차 — JPEG 구조 검사(순수 함수): SOI 뒤 마커 체인을 SOS 까지 따라가며 길이(≥ 2 · 파일 안) · SOF(C0~CF, C4·C8·CC 제외) 선행 · SOS 전 EOI/SOI 없음을 확인.
    /// 마커 사이 군더더기는 ffmpeg 처럼 다음 FF 까지 건너뛴다. 창(<paramref name="window"/>)을 벗어나 판정할 수 없으면 true(종전 동작).
    /// 실측: 본문이 쓰레기·FF·0 인 JPEG 은 ffmpeg <c>-loop 1</c> 이 끝나지 않음(20초+) → 전부 이 검사로 차단 · 뒷부분만 손상은 ffmpeg 가 디코드(통과 유지).
    /// </summary>
    public static bool IsJpegStructureValid(ReadOnlySpan<byte> window, long length)
    {
        if (window.Length < 4 || window[0] != 0xFF || window[1] != 0xD8) return false;
        var p = 2;
        var sof = false;
        while (true)
        {
            while (p < window.Length && window[p] != 0xFF) p++;   // 군더더기
            while (p < window.Length && window[p] == 0xFF) p++;   // 채움 바이트
            if (p >= window.Length) return true;                  // 창 밖 = 판정 보류
            var m = window[p++];
            if (m == 0x00) continue;                              // FF00 — 마커 아님
            if (m is 0xD8 or 0xD9) return false;                  // SOS 전 SOI/EOI = 영상 데이터 없음
            if (m is (>= 0xD0 and <= 0xD7) or 0x01) continue;     // 길이 없는 단독 마커
            if (p + 2 > window.Length) return true;
            var len = (window[p] << 8) | window[p + 1];
            if (len < 2 || p + (long)len > length) return false;
            if (m == 0xDA) return sof;                            // SOS — SOF 가 먼저 와야 디코드 가능
            if (m is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC)) sof = true;
            p += len;
        }
    }

    /// <summary>
    /// 🧯 19차 — BMP 구조 검사(순수 함수): DIB 헤더 크기(12·40·52·56·64·108·124) · 평면 1 · 0 &lt; 가로 · 세로 ≠ 0(≤ <see cref="MaxLogoDimension"/>) ·
    /// 비트 수(1·4·8·16·24·32) · 압축(0·1·2·3·6) · 팔레트 수 ≤ 2^비트(≤ 8비트) · 화소 오프셋이 헤더 뒤·파일 안 · 비압축은 행 × 높이가 파일 안.
    /// 실측: 본문이 쓰레기·FF 인 BMP(압축·팔레트 필드 손상)는 ffmpeg <c>-loop 1</c> 이 끝나지 않음 → 차단 · 0 본문(검은 화면)은 정상 디코드(통과).
    /// </summary>
    public static bool IsBmpStructureValid(ReadOnlySpan<byte> window, long length)
    {
        if (window.Length < 26 || window[0] != (byte)'B' || window[1] != (byte)'M') return false;
        var off = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(window.Slice(10, 4));
        var dib = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(window.Slice(14, 4));
        if (dib is not (12 or 40 or 52 or 56 or 64 or 108 or 124) || window.Length < 14 + dib) return false;
        long w, h;
        int planes, bpp;
        uint comp = 0, colors = 0;
        if (dib == 12)
        {
            w = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(window.Slice(18, 2));
            h = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(window.Slice(20, 2));
            planes = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(window.Slice(22, 2));
            bpp = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(window.Slice(24, 2));
        }
        else
        {
            w = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(window.Slice(18, 4));
            h = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(window.Slice(22, 4));
            planes = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(window.Slice(26, 2));
            bpp = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(window.Slice(28, 2));
            comp = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(window.Slice(30, 4));
            colors = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(window.Slice(46, 4));
        }
        var absH = Math.Abs(h);
        if (planes != 1 || w <= 0 || absH == 0 || w > MaxLogoDimension || absH > MaxLogoDimension) return false;
        if (bpp is not (1 or 4 or 8 or 16 or 24 or 32) || comp is not (0 or 1 or 2 or 3 or 6)) return false;
        if (bpp <= 8 && colors > (1u << bpp)) return false;
        if (off < 14 + dib || off > length) return false;
        var stride = (w * bpp + 31) / 32 * 4;
        return comp is 1 or 2 || off + stride * absH <= length;   // RLE 는 압축 길이를 헤더로 알 수 없다
    }

    /// <summary>GIF 시그니처(GIF87a · GIF89a).</summary>
    public static bool IsGifSignature(ReadOnlySpan<byte> head)
        => head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8);

    /// <summary>
    /// 🎞 20차 — 로고 파일이 GIF 인지(앞 6바이트 시그니처 · 확장자 무관). ffmpeg gif 디먹서는 image2 의 <c>-loop 1</c> 을 몰라
    /// ("Option loop not found") 정상 GIF 도 아웃트로가 항상 실패했다 → GIF 는 <c>-stream_loop -1</c> 로 반복한다. 읽기 실패 = false.
    /// </summary>
    public static bool IsGifFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
            Span<byte> sig = stackalloc byte[6];
            return fs.Length >= sig.Length && fs.ReadAtLeast(sig, sig.Length, throwOnEndOfStream: false) == sig.Length && IsGifSignature(sig);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// 🧯 20차 — GIF 구조 검사(순수 함수): 논리 화면(가로·세로 ≠ 0) · 전역 팔레트 길이 → 첫 이미지 서술자까지 블록 체인(확장 0x21 의 하위 블록 길이 · 소개자 0x2C/0x21 외 = 무효 ·
    /// 이미지 전 종료자 0x3B = 프레임 없음) · 이미지 위치(left &lt; 화면 가로 · top &lt; 화면 세로) · LZW 최소 코드 크기 1~11 — ffmpeg gif 디코더가 오류를 내는 조건과 같다.
    /// LZW 본문은 디코딩 없이 판별하지 않는다(뒤쪽 손상은 ffmpeg 도 디코드). 창(<paramref name="window"/>)을 벗어나 판정할 수 없으면 true(판정 보류).
    /// 실측: 본문이 쓰레기·FF·0 인 GIF 는 ffmpeg 가 프레임 0장 → <c>-stream_loop -1</c> 입력이 끝나지 않음 → 이 검사로 차단 · 뒤 절반 손상은 디코드(통과).
    /// </summary>
    public static bool IsGifStructureValid(ReadOnlySpan<byte> window, long length)
    {
        if (window.Length < 13 || !IsGifSignature(window)) return false;
        int sw = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(window.Slice(6, 2));
        int sh = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(window.Slice(8, 2));
        if (sw == 0 || sh == 0) return false;
        var whole = window.Length >= length;
        long p = 13;
        if ((window[10] & 0x80) != 0) p += 3L << ((window[10] & 7) + 1);
        while (true)
        {
            if (p >= window.Length) return !whole;                   // 창 밖 = 판정 보류 · 파일 끝 = 이미지 없음
            var b = window[(int)p++];
            if (b == 0x2C)
            {
                if (p + 9 > window.Length) return !whole;
                int left = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(window.Slice((int)p, 2));
                int top = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(window.Slice((int)p + 2, 2));
                var flags = window[(int)p + 8];
                if (left >= sw || top >= sh) return false;
                p += 9;
                if ((flags & 0x80) != 0) p += 3L << ((flags & 7) + 1);
                if (p >= window.Length) return !whole;
                return window[(int)p] is >= 1 and <= 11;            // LZW 최소 코드 크기(ffmpeg: 1 ≤ csize < 12)
            }
            if (b != 0x21) return false;                              // 0x3B(이미지 전 종료) · 그 밖 = 프레임 없음
            if (p >= window.Length) return !whole;
            p++;                                                      // 확장 레이블
            while (true)
            {
                if (p >= window.Length) return !whole;
                var size = window[(int)p++];
                if (size == 0) break;
                p += size;
            }
        }
    }

    /// <summary>
    /// 🧯 20차 — WEBP 구조 검사(순수 함수): RIFF 청크 체인을 따라 첫 <c>VP8 </c>(손실) 청크를 찾아 ffmpeg VP8 프레임 헤더 검사를 그대로 재현한다 —
    /// 청크 길이(짝수 패딩 포함) ≤ 남은 길이 · 키프레임 · 1차 파티션 길이 · 시작 코드 9D 01 2A · 가로·세로 ≠ 0 · 불 디코더로 1차 헤더(색 공간 · 세그먼트 · 루프 필터 ·
    /// 델타)를 읽어 계수 파티션 수와 길이 표가 남은 데이터 안인지(ffmpeg "Invalid partitions"). <c>VP8L</c>(무손실) · 확장/애니메이션 청크만 있는 파일 ·
    /// 창 밖은 종전대로 통과(헤더 검사까지 · 타임아웃이 막는다).
    /// 실측: 본문이 쓰레기·FF 인 WEBP 는 "Invalid partitions" 로 프레임 0장 → <c>-loop 1</c> 무한 대기 → 이 검사로 차단 · 0 · 뒤 절반 손상은 디코드(통과).
    /// </summary>
    public static bool IsWebpStructureValid(ReadOnlySpan<byte> window, long length)
    {
        if (window.Length < 20 || !window.StartsWith("RIFF"u8) || !window.Slice(8, 4).SequenceEqual("WEBP"u8)) return false;
        long p = 12;
        while (length - p > 8)
        {
            if (p + 8 > window.Length) return true;                   // 창 밖 = 판정 보류
            var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(window.Slice((int)p + 4, 4));
            var vp8 = window.Slice((int)p, 4).SequenceEqual("VP8 "u8);
            if (window.Slice((int)p, 4).SequenceEqual("VP8L"u8)) return true;
            var padded = (long)size + (size & 1);
            var data = p + 8;
            if (size == uint.MaxValue || length - data < padded) return !vp8;   // ffmpeg: 남은 데이터보다 큰 청크 → 중단(VP8 이면 프레임 없음)
            if (vp8) return IsVp8KeyframeValid(window, data, padded, length);
            p = data + padded;
        }
        return true;                                                  // VP8 청크 없음(애니메이션 등) = 판정 보류
    }

    /// <summary>ffmpeg <c>vp8_decode_frame_header</c> + <c>setup_partitions</c> 의 실패 조건(키프레임 · 정지 영상 1장 기준).</summary>
    private static bool IsVp8KeyframeValid(ReadOnlySpan<byte> window, long data, long packet, long length)
    {
        if (packet < 3) return false;
        if (data + 10 > window.Length) return window.Length < length;   // 창 밖 = 판정 보류 · 파일 끝 = 헤더 부족
        var tag = window[(int)data] | (window[(int)data + 1] << 8) | (window[(int)data + 2] << 16);
        if ((tag & 1) != 0) return false;                             // 인터 프레임 — 앞 키프레임 없음
        long headerSize = tag >> 5;
        var bufSize = packet - 3;
        if (headerSize > bufSize - 7) return false;                   // "Header size larger than data provided"
        if (window[(int)data + 3] != 0x9D || window[(int)data + 4] != 0x01 || window[(int)data + 5] != 0x2A) return false;
        var w = (window[(int)data + 6] | (window[(int)data + 7] << 8)) & 0x3FFF;
        var h = (window[(int)data + 8] | (window[(int)data + 9] << 8)) & 0x3FFF;
        if (w == 0 || h == 0 || headerSize < 1) return false;
        bufSize -= 7;
        var first = data + 10;
        if (first + headerSize + 3 * 3 + 2 > window.Length && window.Length < length) return true;   // 창 밖 = 판정 보류
        var rac = new Vp8BoolDecoder(window, first, first + headerSize);
        rac.Bit(); rac.Bit();                                         // 색 공간 · 클램핑
        if (rac.Bit())                                                // 세그먼트
        {
            var updateMap = rac.Bit();
            if (rac.Bit())
            {
                rac.Bit();
                for (var i = 0; i < 4; i++) rac.SignedSkip(7);
                for (var i = 0; i < 4; i++) rac.SignedSkip(6);
            }
            if (updateMap) for (var i = 0; i < 3; i++) if (rac.Bit()) rac.Uint(8);
        }
        rac.Bit(); rac.Uint(6); rac.Uint(3);                          // 필터 종류 · 레벨 · 선명도
        if (rac.Bit() && rac.Bit())                                   // 루프 필터 델타 사용 · 갱신
            for (var i = 0; i < 8; i++) if (rac.Bit()) { rac.Uint(6); rac.Bit(); }
        var parts = 1 << rac.Uint(2);
        bufSize -= headerSize;
        var sizes = first + headerSize;
        bufSize -= 3 * (parts - 1);
        if (bufSize < 0) return false;
        for (var i = 0; i < parts - 1; i++)
        {
            var at = sizes + 3 * i;
            long size = Vp8BoolDecoder.ByteAt(window, at) | (Vp8BoolDecoder.ByteAt(window, at + 1) << 8) | (Vp8BoolDecoder.ByteAt(window, at + 2) << 16);
            if (bufSize - size < 0 || size < 1) return false;
            bufSize -= size;
        }
        return bufSize >= 1;
    }

    /// <summary>ffmpeg <c>VPXRangeCoder</c>(vpx_rac_renorm · vpx_rac_get_prob 128) 그대로 — 버퍼 밖은 0(ffmpeg 패딩).</summary>
    private ref struct Vp8BoolDecoder
    {
        private readonly ReadOnlySpan<byte> _b;
        private readonly long _end;
        private long _pos;
        private uint _code;
        private int _high;
        private int _bits;

        public Vp8BoolDecoder(ReadOnlySpan<byte> b, long start, long end)
        {
            _b = b;
            _end = end;
            _high = 255;
            _bits = -16;
            _code = (uint)((ByteAt(b, start) << 16) | (ByteAt(b, start + 1) << 8) | ByteAt(b, start + 2));
            _pos = start + 3;
        }

        public static int ByteAt(ReadOnlySpan<byte> b, long i) => i >= 0 && i < b.Length ? b[(int)i] : 0;

        public bool Bit()
        {
            var shift = _high == 0 ? 8 : 7 - System.Numerics.BitOperations.Log2((uint)_high);
            _high <<= shift;
            var code = _code << shift;
            _bits += shift;
            if (_bits >= 0 && _pos < _end)
            {
                code |= (uint)((ByteAt(_b, _pos) << 8) | ByteAt(_b, _pos + 1)) << _bits;
                _pos += 2;
                _bits -= 16;
            }
            var low = 1 + (((_high - 1) * 128) >> 8);
            var lowShift = (uint)low << 16;
            var bit = code >= lowShift;
            if (bit) { _high -= low; _code = code - lowShift; }
            else { _high = low; _code = code; }
            return bit;
        }

        public int Uint(int n)
        {
            var v = 0;
            while (n-- > 0) v = (v << 1) | (Bit() ? 1 : 0);
            return v;
        }

        public void SignedSkip(int n)
        {
            if (!Bit()) return;
            Uint(n);
            Bit();
        }
    }

    /// <summary>
    /// 🧯 18차 — PNG 본문 검사(순수 함수): 청크 구조(첫 IHDR 13B · 연속 IDAT ≥ 1 · 파일 끝 IEND) · 청크별 CRC-32 ·
    /// IDAT zlib 해제 길이 = IHDR 기대 원본 길이(Adam7 포함) · 행 필터 바이트 0~4. 헤더는 정상이고 IDAT 만 손상된 로고(17차 실측: ffmpeg 무한 대기 →
    /// 타임아웃까지 수 분)를 ffmpeg 실행 전에 차단한다. 해제는 스트리밍(고정 버퍼)이라 원본 크기만큼 할당하지 않는다.
    /// </summary>
    public static bool IsPngBodyValid(ReadOnlySpan<byte> png)
    {
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (png.Length < 8 + 25 + 12 || !png.StartsWith(sig)) return false;
        var p = 8;
        var first = true;
        var end = false;
        var idatState = 0;   // 0 = 아직 없음 · 1 = IDAT 진행 중 · 2 = IDAT 끝남(뒤에 또 나오면 무효)
        uint w = 0, h = 0;
        byte depth = 0, color = 0, interlace = 0;
        using var idat = new MemoryStream();
        while (p + 12 <= png.Length)
        {
            var len = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.Slice(p, 4));
            if (len > (uint)(png.Length - p - 12)) return false;
            var type = png.Slice(p + 4, 4);
            var data = png.Slice(p + 8, (int)len);
            var crc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.Slice(p + 8 + (int)len, 4));
            if (crc != PromptFlowStudio.Services.VisualPolish.PeakEmotion3dgsThumbnailSynthesizer.Crc32(type, data)) return false;
            if (first)
            {
                if (!type.SequenceEqual("IHDR"u8) || len != 13) return false;
                w = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data);
                h = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4));
                depth = data[8]; color = data[9]; interlace = data[12];
                if (w == 0 || h == 0 || w > MaxLogoDimension || h > MaxLogoDimension || interlace > 1 || data[10] != 0 || data[11] != 0) return false;
                first = false;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (idatState == 2) return false;
                idatState = 1;
                idat.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8)) { end = p + 12 + (int)len == png.Length; break; }
            else if (idatState == 1) idatState = 2;
            p += 12 + (int)len;
        }
        if (!end || idatState == 0) return false;

        var channels = color switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        var bpp = channels * depth;   // 화소당 비트
        if (channels == 0 || depth is not (1 or 2 or 4 or 8 or 16) || (color is 2 or 4 or 6 && depth < 8) || (color == 3 && depth > 8)) return false;

        // Adam7 패스(또는 단일 패스) 행 길이·행 수 — 원본 = Σ 행 수 × (1 + 행 바이트)
        Span<long> rowLen = stackalloc long[7];
        Span<long> rows = stackalloc long[7];
        var passes = 1;
        if (interlace == 0) { rowLen[0] = 1 + ((long)w * bpp + 7) / 8; rows[0] = h; }
        else
        {
            ReadOnlySpan<int> x0 = [0, 4, 0, 2, 0, 1, 0], dx = [8, 8, 4, 4, 2, 2, 1];
            ReadOnlySpan<int> y0 = [0, 0, 4, 0, 2, 0, 1], dy = [8, 8, 8, 4, 4, 2, 2];
            passes = 7;
            for (var i = 0; i < 7; i++)
            {
                var pw = (w + dx[i] - 1 - x0[i]) / dx[i];
                var ph = (h + dy[i] - 1 - y0[i]) / dy[i];
                rowLen[i] = pw == 0 ? 0 : 1 + ((long)pw * bpp + 7) / 8;
                rows[i] = pw == 0 ? 0 : ph;
            }
        }

        try
        {
            idat.Position = 0;
            using var z = new System.IO.Compression.ZLibStream(idat, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true);
            var buf = new byte[16384];
            var pass = 0;
            long row = 0, col = 0;
            while (pass < passes && rows[pass] == 0) pass++;
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                for (var i = 0; i < n;)
                {
                    if (pass >= passes) return false;              // 기대 길이 초과
                    if (col == 0 && buf[i] > 4) return false;      // 행 필터 바이트 0~4
                    var take = (int)Math.Min(n - i, rowLen[pass] - col);
                    i += take; col += take;
                    if (col == rowLen[pass])
                    {
                        col = 0;
                        if (++row == rows[pass]) { row = 0; pass++; while (pass < passes && rows[pass] == 0) pass++; }
                    }
                }
            }
            return pass >= passes;                                  // 기대 길이 미달 = 잘린 IDAT
        }
        catch (InvalidDataException) { return false; }
    }

    /// <summary>로고 자동 탐색 상위 폴더 단계 수 — 실행 폴더(bin\Release\net8.0-windows) → 프로젝트 → 레포 루트까지.</summary>
    public const int LogoSearchLevels = 5;

    /// <summary>
    /// 🔎 로고 자동 탐색 — <paramref name="startDir"/> 부터 상위 <see cref="LogoSearchLevels"/>단계까지 <c>logo*.png</c> 첫 파일(이름 서수 정렬).
    /// 없거나 접근 불가면 null(예외 미전파).
    /// </summary>
    public static string? FindDefaultLogo(string? startDir, Func<string, IEnumerable<string>>? enumerate = null)
    {
        if (string.IsNullOrWhiteSpace(startDir)) return null;
        enumerate ??= static d => Directory.Exists(d) ? Directory.EnumerateFiles(d, "logo*.png", SearchOption.TopDirectoryOnly) : [];
        DirectoryInfo? dir;
        try { dir = new DirectoryInfo(startDir); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
        for (var level = 0; dir is not null && level <= LogoSearchLevels; level++, dir = dir.Parent)
        {
            try
            {
                string? best = null;
                foreach (var f in enumerate(dir.FullName))
                {
                    if (!f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    if (best is null || string.CompareOrdinal(Path.GetFileName(f), Path.GetFileName(best)) < 0) best = f;
                }
                if (best is not null) return best;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return null;
    }

    /// <summary>문구 정리 — 개행·제어문자 제거 · 최대 <see cref="MaxTextLength"/>자 · 공백뿐이면 null.</summary>
    public static string? CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text) if (!char.IsControl(ch)) sb.Append(ch);
        var s = sb.ToString().Trim();
        if (s.Length == 0) return null;
        return s.Length > MaxTextLength ? s[..MaxTextLength] : s;
    }
}

/// <summary>🏁 아웃트로 덧붙임 결과 — Appended 외에는 본편 유지 · 아웃트로 누락(납품 불가).</summary>
public enum BrandOutroOutcome
{
    Appended = 0,
    /// <summary>ffmpeg 실패 · 산출물 없음 · 입출력 오류.</summary>
    Failed = 1,
    /// <summary>로고 이미지 헤더 검사 실패 — ffmpeg 미실행(사전 차단).</summary>
    LogoInvalid = 2,
    /// <summary>합성 시간 초과 — ffmpeg 프로세스 종료 · 임시 산출물 정리.</summary>
    TimedOut = 3,
    /// <summary>사용자 취소.</summary>
    Canceled = 4,
}

public sealed partial class FFmpegVideoStitchService
{
    /// <summary>아웃트로 합성 임시 산출물 접미사.</summary>
    public const string OutroTempSuffix = ".outro.mp4";

    /// <summary>아웃트로 합성 기본 타임아웃 고정분(초) — 프로브·폰트·카드 준비 + 짧은 본편 재인코딩 여유.</summary>
    public const double OutroTimeoutBaseSec = 60;
    /// <summary>
    /// 아웃트로 합성 기본 타임아웃 본편 1초당 가산(초) — 18차 실측(1080p24 libx264 fast crf18, 24초 본편): 16스레드 3.1초(0.13초/초) ·
    /// 2스레드 제한 21.7초(0.9초/초). 2코어 저사양 대비 3배+ 여유. (17차 8초/초는 24초 본편에 5분 대기 — 과도)
    /// </summary>
    public const double OutroTimeoutPerMainSec = 3;
    /// <summary>아웃트로 합성 기본 타임아웃 상한(초) — 1시간.</summary>
    public const double OutroTimeoutMaxSec = 3600;

    /// <summary>⏱ 아웃트로 합성 타임아웃(테스트/설정 주입) — null = <see cref="DefaultOutroTimeout"/>(본편 길이 비례). 0 이하 = 타임아웃 없음(종전 동작).</summary>
    public TimeSpan? OutroTimeout { get; init; }

    /// <summary>기본 타임아웃 = 60초 + 본편 초 × 3(상한 1시간 · 길이 불명은 고정분만).</summary>
    public static TimeSpan DefaultOutroTimeout(double mainDurationSec)
    {
        var main = mainDurationSec > 0 && double.IsFinite(mainDurationSec) ? mainDurationSec : 0;
        return TimeSpan.FromSeconds(Math.Min(OutroTimeoutMaxSec, OutroTimeoutBaseSec + main * OutroTimeoutPerMainSec));
    }

    /// <summary>아웃트로 결과 → 합본 메시지 조각(성공 문구는 BGM 연장 여부에 따름).</summary>
    public static string OutroMessageOf(BrandOutroOutcome outcome, bool bgmMixed, TimeSpan timeout) => outcome switch
    {
        BrandOutroOutcome.Appended => bgmMixed ? " · 🏁 브랜드 아웃트로 1.5초(BGM 연장·페이드아웃)" : " · 🏁 브랜드 아웃트로 1.5초",
        BrandOutroOutcome.LogoInvalid => " · 브랜드 아웃트로 생략(로고 이미지 손상 — 합성 사전 차단)",
        BrandOutroOutcome.TimedOut => " · 브랜드 아웃트로 생략(합성 시간 초과 " + Math.Ceiling(timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "초)",
        _ => " · 브랜드 아웃트로 생략(ffmpeg 합성 실패)",
    };

    /// <summary>🏁 브랜드 아웃트로 공급자(DI: EngineConfigService.BrandOutro) — null 반환 = 아웃트로 OFF.</summary>
    public Func<BrandOutro?>? BrandOutroProvider { get; init; }

    /// <summary>아웃트로 문구용 폰트 경로(테스트 주입) — 기본 한글 Bold 폰트.</summary>
    public Func<string?>? OutroFontResolver { get; init; }

    private BrandOutro? SafeBrandOutro()
    {
        try
        {
            var o = BrandOutroProvider?.Invoke();
            return o is not null && o.IsUsable(File.Exists) ? o : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.BrandOutro", ex); return null; }
    }

    /// <summary>
    /// 🏁 아웃트로 합성 인자 — 본편(입력 0) 뒤에 1.5초 다크 네이비 카드(로고 중앙 · 기업명/슬로건 하단 · 페이드 인/아웃)를 concat 재인코딩.
    /// 오디오가 있으면 카드 구간은 무음(anullsrc)으로 이어 붙임. 문구는 <c>textfile</c>(UTF-8)로 전달해 필터 이스케이프 문제를 피한다.
    /// </summary>
    public static string[] BuildBrandOutroArgs(string videoPath, string? logoPath, int width, int height, double fps, bool hasAudio,
                                               string? fontPath, string? companyTextFile, string? sloganTextFile, string outputPath)
        => BuildBrandOutroArgs(videoPath, logoPath, width, height, fps, hasAudio, fontPath, companyTextFile, sloganTextFile, outputPath, logoIsGif: false);

    /// <summary>
    /// <see cref="BuildBrandOutroArgs(string, string?, int, int, double, bool, string?, string?, string?, string)"/> + 🎞 20차 GIF 로고 —
    /// <paramref name="logoIsGif"/>=true 면 로고 입력을 <c>-loop 1</c>(image2 전용 · gif 디먹서는 "Option loop not found") 대신 <c>-stream_loop -1</c> 로 반복
    /// (정지 GIF 는 같은 1장 · 움직이는 GIF 는 1.5초 동안 재생 반복). 그 밖의 인자는 문자열까지 동일.
    /// </summary>
    public static string[] BuildBrandOutroArgs(string videoPath, string? logoPath, int width, int height, double fps, bool hasAudio,
                                               string? fontPath, string? companyTextFile, string? sloganTextFile, string outputPath, bool logoIsGif)
    {
        ArgumentNullException.ThrowIfNull(videoPath);
        ArgumentNullException.ThrowIfNull(outputPath);
        var w = width > 0 ? width : FallbackWidth;
        var h = height > 0 ? height : FallbackHeight;
        var r = fps > 0 && fps <= MaxNormalizeFps ? fps : DefaultNormalizeFps;
        var inv = CultureInfo.InvariantCulture;
        var dur = BrandOutro.DurationSec.ToString("0.###", inv);

        var args = new List<string>(48) { "-y", "-hide_banner", "-loglevel", "error", "-i", videoPath };
        var next = 1;
        var logoIdx = -1;
        if (!string.IsNullOrWhiteSpace(logoPath))
        {
            if (logoIsGif) args.AddRange(["-stream_loop", "-1", "-t", dur, "-i", logoPath]);
            else args.AddRange(["-loop", "1", "-t", dur, "-i", logoPath]);
            logoIdx = next++;
        }
        var silenceIdx = -1;
        if (hasAudio)
        {
            args.AddRange(["-f", "lavfi", "-t", dur, "-i", "anullsrc=r=48000:cl=stereo"]);
            silenceIdx = next;
        }

        var f = new StringBuilder(640);
        AppendOutroCardGraph(f, logoIdx, w, h, r, fontPath, companyTextFile, sloganTextFile);
        f.Append("[0:v]setsar=1,format=yuv420p[mv];");
        if (hasAudio)
        {
            f.Append("[0:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[ma];");
            f.Append('[').Append(silenceIdx.ToString(inv)).Append(":a]aformat=sample_fmts=fltp:channel_layouts=stereo[oa];");
            f.Append("[mv][ma][ov][oa]concat=n=2:v=1:a=1[v][a]");
        }
        else f.Append("[mv][ov]concat=n=2:v=1:a=0[v]");

        args.Add("-filter_complex"); args.Add(f.ToString());
        args.AddRange(["-map", "[v]"]);
        if (hasAudio) args.AddRange(["-map", "[a]", "-c:a", "aac", "-b:a", "192k"]);
        args.AddRange(["-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p", "-movflags", "+faststart", outputPath]);
        return args.ToArray();
    }

    /// <summary>
    /// 아웃트로 카드 그래프(<c>…[ov];</c>) — 다크 네이비 배경 → 로고(입력 <paramref name="logoIdx"/> · 음수 = 없음) → 기업명/슬로건 → 페이드 인/아웃 · <c>setsar=1</c>.
    /// 재인코딩 덧붙임(<see cref="BuildBrandOutroArgs(string, string?, int, int, double, bool, string?, string?, string?, string, bool)"/>)과
    /// 단독 클립(<see cref="BuildOutroClipArgs"/>)이 같은 그래프를 쓴다 → 카드 모양 동일.
    /// </summary>
    private static void AppendOutroCardGraph(StringBuilder f, int logoIdx, int w, int h, double r, string? fontPath, string? companyTextFile, string? sloganTextFile)
    {
        var inv = CultureInfo.InvariantCulture;
        var dur = BrandOutro.DurationSec.ToString("0.###", inv);
        var fadeOutAt = (BrandOutro.DurationSec - BrandOutro.FadeSec).ToString("0.###", inv);
        var fade = BrandOutro.FadeSec.ToString("0.###", inv);
        f.Append("color=c=").Append(BrandOutro.BackgroundColor).Append(":s=").Append(w.ToString(inv)).Append('x').Append(h.ToString(inv))
         .Append(":r=").Append(r.ToString("0.###", inv)).Append(":d=").Append(dur).Append(",format=yuv420p[ob];");
        var cur = "ob";
        if (logoIdx >= 0)
        {
            f.Append('[').Append(logoIdx.ToString(inv)).Append(":v]scale=w=").Append((w * 2 / 5).ToString(inv)).Append(":h=").Append((h * 2 / 5).ToString(inv))
             .Append(":force_original_aspect_ratio=decrease,format=rgba[lg];");
            f.Append("[ob][lg]overlay=x=(W-w)/2:y=(H-h)/2-").Append((h * 8 / 100).ToString(inv)).Append(":eof_action=pass[o1];");
            cur = "o1";
        }
        var hasFont = !string.IsNullOrWhiteSpace(fontPath);
        if (hasFont && !string.IsNullOrWhiteSpace(companyTextFile))
        {
            f.Append('[').Append(cur).Append("]drawtext=fontfile=").Append(EscapeFilterPath(fontPath!)).Append(":textfile=").Append(EscapeFilterPath(companyTextFile))
             .Append(":fontcolor=white:fontsize=").Append((h / 14).ToString(inv)).Append(":x=(w-text_w)/2:y=").Append((h * 70 / 100).ToString(inv)).Append("[o2];");
            cur = "o2";
        }
        if (hasFont && !string.IsNullOrWhiteSpace(sloganTextFile))
        {
            f.Append('[').Append(cur).Append("]drawtext=fontfile=").Append(EscapeFilterPath(fontPath!)).Append(":textfile=").Append(EscapeFilterPath(sloganTextFile))
             .Append(":fontcolor=0xC8D2E6:fontsize=").Append((h / 26).ToString(inv)).Append(":x=(w-text_w)/2:y=").Append((h * 80 / 100).ToString(inv)).Append("[o3];");
            cur = "o3";
        }
        f.Append('[').Append(cur).Append("]fade=t=in:st=0:d=").Append(fade).Append(",fade=t=out:st=").Append(fadeOutAt).Append(":d=").Append(fade)
         .Append(",setsar=1[ov];");
    }

    /// <summary>
    /// 아웃트로 덧붙임 → 합본 자리 교체. 로고는 헤더 검사로 사전 차단, ffmpeg 는 취소 토큰과 연동된 타임아웃(<paramref name="timeout"/>) 아래 실행.
    /// 실패·시간 초과·취소 시 임시 파일 정리 · 원본(본편) 유지.
    /// </summary>
    private async Task<BrandOutroOutcome> AppendBrandOutroAsync(string videoPath, BrandOutro outro, bool knownAudio, TimeSpan timeout, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return BrandOutroOutcome.Failed;
        var hasLogo = outro.HasLogo(File.Exists);
        if (hasLogo && !BrandOutro.IsLogoFileValid(outro.LogoPath))
        {
            Program.Log("Stitch.BrandOutro", new InvalidDataException("로고 이미지 헤더 검사 실패 — 아웃트로 합성 사전 차단: " + Path.GetFileName(outro.LogoPath)));
            return BrandOutroOutcome.LogoInvalid;
        }
        var full = Path.GetFullPath(videoPath);
        var tmp = full + OutroTempSuffix;
        var companyFile = full + ".outro1.txt";
        var sloganFile = full + ".outro2.txt";
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero) guard.CancelAfter(timeout);
        var gt = guard.Token;
        try
        {
            var probe = await SafeProbeAsync(ffmpeg, full, gt).ConfigureAwait(false);
            if (gt.IsCancellationRequested) return OutcomeOfCancel(ct);
            var hasAudio = knownAudio || probe?.HasAudio == true;
            string? font;
            try { font = (OutroFontResolver ?? (static () => PromptFlowStudio.Services.Media.FontResolver.FindKoreanFont(bold: true)))(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.OutroFont", ex); font = null; }
            var company = BrandOutro.CleanText(outro.Company);
            var slogan = BrandOutro.CleanText(outro.Slogan);
            if (company is not null) File.WriteAllText(companyFile, company, new UTF8Encoding(false));
            if (slogan is not null) File.WriteAllText(sloganFile, slogan, new UTF8Encoding(false));
            var args = BuildBrandOutroArgs(full, hasLogo ? Path.GetFullPath(outro.LogoPath!) : null,
                probe?.Width ?? 0, probe?.Height ?? 0, probe?.Fps ?? 0, hasAudio, font,
                company is null ? null : companyFile, slogan is null ? null : sloganFile, tmp, logoIsGif: hasLogo && BrandOutro.IsGifFile(outro.LogoPath));
            var ran = await _run(ffmpeg, args, gt).ConfigureAwait(false);
            if (gt.IsCancellationRequested)
            {
                var o = OutcomeOfCancel(ct);
                if (o == BrandOutroOutcome.TimedOut) Program.Log("Stitch.BrandOutro", new TimeoutException("아웃트로 합성 시간 초과(" + timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + "초) — ffmpeg 종료 · 본편 유지"));
                return o;
            }
            if (!ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return BrandOutroOutcome.Failed;
            File.Move(tmp, full, overwrite: true);
            return BrandOutroOutcome.Appended;
        }
        catch (OperationCanceledException) when (gt.IsCancellationRequested) { return OutcomeOfCancel(ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Program.Log("Stitch.BrandOutro", ex);
            return BrandOutroOutcome.Failed;
        }
        finally
        {
            TryDelete(tmp);   // 🧯 실패/시간 초과/취소 시 부분 .outro.mp4 잔존 방지
            for (var i = 0; i < 20 && File.Exists(tmp); i++)   // 강제 종료 직후 핸들 해제 지연 대비(최대 2초)
            {
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                TryDelete(tmp);
            }
            TryDelete(companyFile);
            TryDelete(sloganFile);
        }
    }

    // ───────────── 🏁 24차 — 아웃트로 단독 클립 캐시 + 무손실(stream copy) 덧붙임 ─────────────

    /// <summary>
    /// 🏁 24차 — 아웃트로를 단독 클립(1.5초 · <see cref="OutroFrames"/>프레임)으로 만들어 번인된 본편 뒤에 무손실(<c>-c copy</c>)로 붙인다(기본 false = 종전 concat 필터 재인코딩).
    /// 조건: 이 합본이 본편 영상을 마지막으로 직접 인코딩했고(번인 · 그레인 · 마스터 필터 — 그 프리셋/CRF 로 클립을 만든다) 결합 프로브(<see cref="JoinProber"/>)를 쓸 수 있을 때.
    /// 조건이 안 되면 종전 재인코딩 경로. 무손실 경로에 들어선 뒤 규격 불일치(해상도 · 픽셀 포맷 · 24/1 · PTS · 코덱 설정 · 오디오 스트림) · 실패는
    /// 임시 산출물을 지우고 본편 유지(<see cref="BrandOutroOutcome.Failed"/> → 납품 게이트 '브랜드 아웃트로 누락').
    /// </summary>
    public bool LosslessOutro { get; set; }

    /// <summary>♻ 아웃트로 단독 클립 캐시 폴더(컷 캐시 폴더 공유 · 같은 상한) — null = 캐시 없이 매번 렌더. 키 = 카드 인자 + 로고 내용 + 문구 + 폰트 + 인코더 + ffmpeg 지문.</summary>
    public string? OutroCacheDir { get; set; }

    private int _outroCacheHits, _outroLosslessJoins;

    /// <summary>이번 인스턴스에서 캐시로 대신한 아웃트로 클립 렌더 수.</summary>
    public int OutroCacheHits => Volatile.Read(ref _outroCacheHits);
    /// <summary>이번 인스턴스에서 무손실로 붙인 아웃트로 수.</summary>
    public int OutroLosslessJoins => Volatile.Read(ref _outroLosslessJoins);

    /// <summary>아웃트로 단독 클립 · 결합 목록 임시 산출물 접미사(세션 폴더).</summary>
    public const string OutroClipTempSuffix = ".outroclip.mp4", OutroListTempSuffix = ".outro.concat.txt";
    /// <summary>아웃트로 프레임 수 — 1.5초 × 24fps.</summary>
    public const int OutroFrames = 36;
    /// <summary>무손실 결합 전제 프레임률(ffprobe <c>r_frame_rate</c>).</summary>
    public const string OutroFrameRate = "24/1";

    /// <summary>본편의 마지막 영상 인코딩 설정(libx264 프리셋 · CRF) — 아웃트로 클립을 같은 설정으로 만들어 코덱 설정(SPS/PPS)을 맞춘다.</summary>
    public readonly record struct OutroEncode(string Preset, string Crf);

    /// <summary>인자의 <c>-preset</c> · <c>-crf</c>(libx264 기준 원본 인자) → <see cref="OutroEncode"/>. 둘 중 하나라도 없으면 null.</summary>
    public static OutroEncode? OutroEncodeOf(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? preset = null, crf = null;
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "-preset") preset = args[i + 1];
            else if (args[i] == "-crf") crf = args[i + 1];
        }
        return preset is null || crf is null ? null : new OutroEncode(preset, crf);
    }

    /// <summary>
    /// 무손실 결합 판정용 스트림 규격 — 첫 영상 스트림(코덱 · 프로파일 · 픽셀 포맷 · 해상도 · 프레임률 · 타임베이스 · 색 표지 · 코덱 설정 해시 · 패킷 PTS 수/균일성) +
    /// 첫 오디오 스트림 + 스트림 배치(<c>v</c> · <c>va</c> …).
    /// </summary>
    public sealed record OutroJoinSpec(string VideoCodec, string? Profile, string? PixFmt, int Width, int Height, string? FrameRate, string? TimeBase,
        string? ColorRange, string? ColorSpace, string? ColorTransfer, string? ColorPrimaries, string? ExtradataHash, int Frames, bool PtsUniform,
        string? AudioCodec, int AudioSampleRate, int AudioChannels, string Layout)
    {
        public bool HasAudio => !string.IsNullOrEmpty(AudioCodec);
    }

    /// <summary>결합 프로브 — 실패는 null.</summary>
    public delegate Task<OutroJoinSpec?> OutroJoinProber(string ffmpegExe, string videoPath, CancellationToken ct);

    /// <summary>결합 프로브(테스트 주입). null 이면 기본 실행기일 때만 ffprobe 실측(주입 실행기 = 프로브 없음 → 종전 재인코딩 경로).</summary>
    public OutroJoinProber? JoinProber { get; init; }

    private OutroJoinProber? EffectiveJoinProber => JoinProber ?? (_defaultRunner ? static (f, v, c) => ProbeOutroJoinAsync(f, v, c) : null);

    /// <summary>결합 프로브 인자 — 스트림 규격 + 코덱 설정 MD5(<c>-show_data_hash</c>) + 패킷 PTS 를 JSON 한 번에(디코딩 없음).</summary>
    public static string[] BuildOutroJoinProbeArgs(string videoPath) =>
    [
        "-v", "error", "-show_data_hash", "md5", "-show_entries",
        "stream=index,codec_type,codec_name,profile,pix_fmt,width,height,r_frame_rate,time_base,color_range,color_space,color_transfer,color_primaries,sample_rate,channels,extradata_hash:packet=stream_index,pts",
        "-of", "json", videoPath,
    ];

    /// <summary><see cref="BuildOutroJoinProbeArgs"/> 출력 파싱 — 영상 스트림이 없거나 형식 위반이면 null. 색 표지 <c>unknown</c> · <c>N/A</c> 는 null.</summary>
    public static OutroJoinSpec? ParseOutroJoinSpec(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object || !root.TryGetProperty("streams", out var streams) || streams.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
            static string? Text(System.Text.Json.JsonElement o, string name)
            {
                if (!o.TryGetProperty(name, out var v)) return null;
                var s = v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetRawText() : null;
                return string.IsNullOrEmpty(s) || s is "unknown" or "N/A" ? null : s;
            }
            static int Int(System.Text.Json.JsonElement o, string name)
                => int.TryParse(Text(o, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
            var layout = new StringBuilder(4);
            System.Text.Json.JsonElement video = default, audio = default;
            var videoIndex = -1;
            bool hasVideo = false, hasAudio = false;
            foreach (var s in streams.EnumerateArray())
            {
                if (s.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                var type = Text(s, "codec_type");
                layout.Append(type == "video" ? 'v' : type == "audio" ? 'a' : 'o');
                if (type == "video" && !hasVideo) { video = s; hasVideo = true; videoIndex = Int(s, "index"); }
                else if (type == "audio" && !hasAudio) { audio = s; hasAudio = true; }
            }
            if (!hasVideo || Text(video, "codec_name") is not { } codec) return null;
            var pts = new List<long>(1024);
            if (root.TryGetProperty("packets", out var packets) && packets.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var p in packets.EnumerateArray())
                    if (p.ValueKind == System.Text.Json.JsonValueKind.Object && Int(p, "stream_index") == videoIndex
                        && long.TryParse(Text(p, "pts"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) pts.Add(v);
            pts.Sort();
            var frames = 0;
            var uniform = pts.Count > 1;
            long step = 0;
            for (var i = 0; i < pts.Count; i++)
            {
                if (i > 0 && pts[i] == pts[i - 1]) { uniform = false; continue; }   // 겹친 PTS = 불균일
                frames++;
                if (i == 0) continue;
                var d = pts[i] - pts[i - 1];
                if (step == 0) step = d;
                else if (d != step) uniform = false;
            }
            return new OutroJoinSpec(codec, Text(video, "profile"), Text(video, "pix_fmt"), Int(video, "width"), Int(video, "height"), Text(video, "r_frame_rate"), Text(video, "time_base"),
                Text(video, "color_range"), Text(video, "color_space"), Text(video, "color_transfer"), Text(video, "color_primaries"), Text(video, "extradata_hash"), frames, uniform,
                hasAudio ? Text(audio, "codec_name") : null, hasAudio ? Int(audio, "sample_rate") : 0, hasAudio ? Int(audio, "channels") : 0, layout.ToString());
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>기본 결합 프로브 — ffmpeg 옆 ffprobe 1회(<see cref="BuildOutroJoinProbeArgs"/>). 실패 = null.</summary>
    public static async Task<OutroJoinSpec?> ProbeOutroJoinAsync(string ffmpeg, string video, CancellationToken ct = default)
    {
        var pr = await PromptFlowStudio.Services.Engines.ProcessRunner.RunAsync(MediaProbeCache.ResolveFfprobe(ffmpeg), BuildOutroJoinProbeArgs(video), ct: ct).ConfigureAwait(false);
        return pr.Started && pr.ExitCode == 0 ? ParseOutroJoinSpec(pr.StdOut) : null;
    }

    private static async Task<OutroJoinSpec?> SafeJoinProbeAsync(OutroJoinProber prober, string ffmpeg, string video, CancellationToken ct)
    {
        try { return await prober(ffmpeg, video, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.OutroJoinProbe", ex); return null; }
    }

    /// <summary>타임베이스(<c>1/12288</c>) 분모 — 형식 위반은 0.</summary>
    public static int TimeBaseDenominator(string? timeBase)
        => timeBase is not null && timeBase.StartsWith("1/", StringComparison.Ordinal)
           && int.TryParse(timeBase.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 0;

    /// <summary>
    /// 본편이 무손실 결합 전제를 채우는지(순수 함수) — null = 가능, 아니면 사유. h264 · yuv420p · 짝수 해상도 · 24/1 · 타임베이스 1/N · PTS 균일 · 코덱 설정 해시 ·
    /// 스트림 배치 <c>v</c> 또는 <c>va</c>(오디오는 aac 모노/스테레오).
    /// </summary>
    public static string? OutroJoinBlocker(OutroJoinSpec main)
    {
        ArgumentNullException.ThrowIfNull(main);
        if (!string.Equals(main.VideoCodec, MotionFilterCompiler.StandardVideoCodec, StringComparison.OrdinalIgnoreCase)) return "코덱(" + main.VideoCodec + ")";
        if (!string.Equals(main.PixFmt, MotionFilterCompiler.StandardPixFmt, StringComparison.OrdinalIgnoreCase)) return "픽셀 포맷(" + (main.PixFmt ?? "불명") + ")";
        if (main.Width <= 0 || main.Height <= 0 || (main.Width & 1) != 0 || (main.Height & 1) != 0) return "해상도";
        if (!string.Equals(main.FrameRate, OutroFrameRate, StringComparison.Ordinal) || TimeBaseDenominator(main.TimeBase) == 0) return "타임베이스(" + (main.FrameRate ?? "불명") + ")";
        if (main.Frames <= 0 || !main.PtsUniform) return "PTS 불균일";
        if (string.IsNullOrEmpty(main.ExtradataHash)) return "코덱 설정 불명";
        if (main.HasAudio ? main.Layout != "va" : main.Layout != "v") return "스트림 배치(" + main.Layout + ")";
        if (main.HasAudio && (!string.Equals(main.AudioCodec, "aac", StringComparison.OrdinalIgnoreCase) || main.AudioSampleRate <= 0 || main.AudioChannels is not (1 or 2))) return "오디오 스트림";
        return null;
    }

    /// <summary>
    /// 본편 대 아웃트로 클립 규격 비교(순수 함수) — null = 무손실 복사 가능, 아니면 불일치 사유(해상도 · 픽셀 포맷 · 타임베이스 · PTS · 코덱 설정 · 오디오 스트림).
    /// 코덱 설정(SPS/PPS) 해시가 같아야 한다 — 다르면 MP4 한 트랙에 설정이 둘이 되어 일부 재생기에서 아웃트로가 깨진다.
    /// </summary>
    public static string? OutroJoinMismatch(OutroJoinSpec main, OutroJoinSpec clip, bool compareAudio)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(clip);
        static bool Eq(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        if (!Eq(main.VideoCodec, clip.VideoCodec)) return "코덱";
        if (main.Width != clip.Width || main.Height != clip.Height) return "해상도";
        if (!Eq(main.PixFmt, clip.PixFmt)) return "픽셀 포맷";
        if (!Eq(main.FrameRate, clip.FrameRate) || !Eq(main.TimeBase, clip.TimeBase)) return "타임베이스";
        if (clip.Frames != OutroFrames || !clip.PtsUniform) return "PTS";
        if (string.IsNullOrEmpty(main.ExtradataHash) || !Eq(main.ExtradataHash, clip.ExtradataHash) || !Eq(main.Profile, clip.Profile)) return "코덱 설정";
        if (compareAudio && (main.Layout != clip.Layout || !Eq(main.AudioCodec, clip.AudioCodec) || main.AudioSampleRate != clip.AudioSampleRate || main.AudioChannels != clip.AudioChannels)) return "오디오 스트림";
        if (!compareAudio && clip.HasAudio) return "오디오 스트림";
        return null;
    }

    /// <summary>
    /// 🏁 아웃트로 단독 클립 인자 — <see cref="AppendOutroCardGraph"/> 카드 1.5초(<see cref="OutroFrames"/>프레임)를 본편(<paramref name="main"/>)과 같은 해상도 · 타임베이스 · 색 표지 ·
    /// 인코딩 설정(<paramref name="encode"/>)으로 만든다. <paramref name="withAudio"/>=true 면 본편 오디오 규격(aac · 샘플레이트 · 채널)의 무음 트랙을 함께.
    /// <paramref name="nvenc"/>=true(본편이 NVENC 비트스트림)면 <see cref="GpuEncodeRunner.RewriteForNvenc"/> 로 같은 치환을 건다(실행기의 단편 CPU 라우팅과 무관하게 본편과 같은 인코더).
    /// 출력 <c>-t 1.5</c> 는 길이 명시(실행기가 x264 클립을 NVENC 로 바꾸지 않게).
    /// </summary>
    public static string[] BuildOutroClipArgs(string? logoPath, bool logoIsGif, OutroJoinSpec main, bool withAudio, OutroEncode encode, bool nvenc,
                                              string? fontPath, string? companyTextFile, string? sloganTextFile, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(outputPath);
        var inv = CultureInfo.InvariantCulture;
        var dur = BrandOutro.DurationSec.ToString("0.###", inv);
        var args = new List<string>(56) { "-y", "-hide_banner", "-loglevel", "error" };
        var next = 0;
        var logoIdx = -1;
        if (!string.IsNullOrWhiteSpace(logoPath))
        {
            if (logoIsGif) args.AddRange(["-stream_loop", "-1", "-t", dur, "-i", logoPath]);
            else args.AddRange(["-loop", "1", "-t", dur, "-i", logoPath]);
            logoIdx = next++;
        }
        var silenceIdx = -1;
        if (withAudio)
        {
            args.AddRange(["-f", "lavfi", "-t", dur, "-i", "anullsrc=r=" + main.AudioSampleRate.ToString(inv) + ":cl=" + (main.AudioChannels == 1 ? "mono" : "stereo")]);
            silenceIdx = next;
        }
        var f = new StringBuilder(640);
        AppendOutroCardGraph(f, logoIdx, main.Width, main.Height, MotionFilterCompiler.StandardFps, fontPath, companyTextFile, sloganTextFile);
        // 색 표지는 프레임 속성으로(출력 옵션 -color_trc 등은 프레임 속성에 덮인다) — 본편에 표지가 있을 때만
        var tags = new StringBuilder(96);
        void Tag(string name, string? value) { if (value is not null) tags.Append(tags.Length == 0 ? "" : ":").Append(name).Append('=').Append(value); }
        Tag("range", main.ColorRange); Tag("colorspace", main.ColorSpace); Tag("color_trc", main.ColorTransfer); Tag("color_primaries", main.ColorPrimaries);
        var outLabel = "[ov]";
        if (tags.Length > 0) { f.Append("[ov]setparams=").Append(tags).Append("[oc]"); outLabel = "[oc]"; }
        else f.Length--;   // 끝 ';'
        args.Add("-filter_complex"); args.Add(f.ToString());
        args.AddRange(["-map", outLabel]);
        if (withAudio) args.AddRange(["-map", silenceIdx.ToString(inv) + ":a:0", "-c:a", "aac", "-b:a", "192k", "-ar", main.AudioSampleRate.ToString(inv), "-ac", main.AudioChannels.ToString(inv)]);
        else args.Add("-an");
        args.AddRange(["-c:v", "libx264", "-preset", encode.Preset, "-crf", encode.Crf, "-pix_fmt", MotionFilterCompiler.StandardPixFmt,
                       "-frames:v", OutroFrames.ToString(inv), "-video_track_timescale", TimeBaseDenominator(main.TimeBase).ToString(inv), "-t", dur, "-movflags", "+faststart", outputPath]);
        var plain = args.ToArray();
        return nvenc ? GpuEncodeRunner.RewriteForNvenc(plain) ?? plain : plain;
    }

    /// <summary>
    /// 🏁 무손실 결합 인자 — concat demuxer(본편 · 아웃트로 클립) <c>-c copy</c>. <paramref name="audioPath"/> 가 있으면 그 마스터 오디오(BGM · 본편 + 1.5초)를 같은 실행에서 먹스
    /// (<c>-map 1:a:0 -t {전체}</c> — 아웃트로 결합과 BGM 먹스가 프로세스 1회), 없으면 <paramref name="listHasAudio"/> 일 때 목록의 오디오를 그대로 복사.
    /// </summary>
    public static string[] BuildOutroJoinArgs(string listPath, string? audioPath, bool listHasAudio, double totalSec, string outputPath)
    {
        var args = new List<string>(24) { "-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", listPath };
        if (audioPath is not null) args.AddRange(["-i", audioPath, "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", "-t", totalSec.ToString("0.######", CultureInfo.InvariantCulture)]);
        else if (listHasAudio) args.AddRange(["-map", "0:v:0", "-map", "0:a:0", "-c", "copy"]);
        else args.AddRange(["-map", "0:v:0", "-c", "copy"]);
        args.AddRange(["-movflags", "+faststart", outputPath]);
        return args.ToArray();
    }

    /// <summary>
    /// ♻ 아웃트로 클립 캐시 키 — 클립 인자에서 경로 자리를 내용으로 바꾼다: 로고 = 내용 지문 · 문구 파일 = 문구 · 폰트 = 파일 지문 · 출력 = 고정 표지 · + ffmpeg 지문.
    /// 로고 · ffmpeg 지문을 못 구하면 null(캐시 안 함). 해상도 · 타임베이스 · 색 표지 · 프리셋/CRF · 인코더(NVENC/x264) · 오디오 규격은 인자에 들어 있다.
    /// </summary>
    public static string? ComputeOutroClipKey(IReadOnlyList<string> args, string? ffmpegFingerprint, string? logoPath, string? logoFingerprint, string? fontPath, string? fontFingerprint,
                                              string? companyFile, string? company, string? sloganFile, string? slogan, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (string.IsNullOrEmpty(ffmpegFingerprint) || (logoPath is not null && string.IsNullOrEmpty(logoFingerprint))) return null;
        var parts = new string[args.Count + 1];
        parts[0] = ffmpegFingerprint;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (string.Equals(a, outputPath, StringComparison.Ordinal)) a = "<out>";
            else if (logoPath is not null && string.Equals(a, logoPath, StringComparison.Ordinal)) a = "<logo:" + logoFingerprint + ">";
            else
            {
                if (fontPath is not null) a = a.Replace(EscapeFilterPath(fontPath), "<font:" + (fontFingerprint ?? "?") + ">", StringComparison.Ordinal);
                if (companyFile is not null) a = a.Replace(EscapeFilterPath(companyFile), "<company:" + company + ">", StringComparison.Ordinal);
                if (sloganFile is not null) a = a.Replace(EscapeFilterPath(sloganFile), "<slogan:" + slogan + ">", StringComparison.Ordinal);
            }
            parts[i + 1] = a;
        }
        return PhotoStoryCutCache.ComputeBlobKey(PhotoStoryCutCache.OutroPrefix, PhotoStoryCutCache.OutroKeySchema, parts);
    }

    private readonly record struct OutroJoinResult(BrandOutroOutcome Outcome, bool AudioMuxed);

    /// <summary>
    /// 🏁 무손실 덧붙임 — ① 본편 결합 프로브 · 전제 확인 ② 단독 클립(♻ 캐시 적중이면 렌더 생략 · 무결성 검증) ③ 규격 비교 ④ concat <c>-c copy</c>
    /// (+ <paramref name="audioTask"/> 의 오디오가 있고 계획 길이가 허용오차 안이면 BGM 마스터 오디오 먹스까지 한 번에) ⑤ 결과 실측(프레임 = 본편 + 36 · PTS 균일 · 코덱 설정 동일) 후 합본 자리 교체.
    /// 어느 단계든 실패 · 불일치 · 시간 초과 · 취소면 임시 산출물을 지우고 본편을 그대로 둔다. <paramref name="audioTask"/> 의 오디오 파일은 호출자가 정리한다
    /// (준비 단계에서 실패하면 이 메서드는 오디오를 기다리지 않고 돌아간다 — 호출자가 끝까지 기다린다).
    /// </summary>
    private async Task<OutroJoinResult> AppendBrandOutroLosslessAsync(string videoPath, BrandOutro outro, OutroEncode encode, Task<(string? AudioPath, bool Mastered)>? audioTask,
                                                                      double audioPlannedSec, TimeSpan timeout, CancellationToken ct)
    {
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var ffmpeg = SafeResolve();
        var prober = EffectiveJoinProber;
        if (ffmpeg is null || prober is null) return new(BrandOutroOutcome.Failed, false);
        var hasLogo = outro.HasLogo(File.Exists);
        if (hasLogo && !BrandOutro.IsLogoFileValid(outro.LogoPath))
        {
            Program.Log("Stitch.BrandOutro", new InvalidDataException("로고 이미지 헤더 검사 실패 — 아웃트로 합성 사전 차단: " + Path.GetFileName(outro.LogoPath)));
            return new(BrandOutroOutcome.LogoInvalid, false);
        }
        var full = Path.GetFullPath(videoPath);
        var tmp = full + OutroTempSuffix;
        var clip = SessionTemp(full + OutroClipTempSuffix);
        var list = SessionTemp(full + OutroListTempSuffix);
        var companyFile = SessionTemp(full + ".outro1.txt");
        var sloganFile = SessionTemp(full + ".outro2.txt");
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero) guard.CancelAfter(timeout);
        var gt = guard.Token;
        OutroJoinResult Canceled()
        {
            var o = OutcomeOfCancel(ct);
            if (o == BrandOutroOutcome.TimedOut) Program.Log("Stitch.BrandOutro", new TimeoutException("아웃트로 합성 시간 초과(" + timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + "초) — ffmpeg 종료 · 본편 유지"));
            return new(o, false);
        }
        static OutroJoinResult Fail(string why)
        {
            Program.Log("Stitch.BrandOutro", new InvalidDataException("아웃트로 무손실 결합 불가 — 본편 유지: " + why));
            return new(BrandOutroOutcome.Failed, false);
        }
        try
        {
            var main = await SafeJoinProbeAsync(prober, ffmpeg, full, gt).ConfigureAwait(false);
            if (gt.IsCancellationRequested) return Canceled();
            if (main is null) return Fail("본편 프로브 실패");
            if (OutroJoinBlocker(main) is { } blocker) return Fail("본편 " + blocker);
            if (PhotoStoryCutCache.IsX264Bitstream(full) is not { } x264) return Fail("본편 인코더 판별 불가");

            string? font;
            try { font = (OutroFontResolver ?? (static () => PromptFlowStudio.Services.Media.FontResolver.FindKoreanFont(bold: true)))(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.OutroFont", ex); font = null; }
            var company = BrandOutro.CleanText(outro.Company);
            var slogan = BrandOutro.CleanText(outro.Slogan);
            if (company is not null) File.WriteAllText(companyFile, company, new UTF8Encoding(false));
            if (slogan is not null) File.WriteAllText(sloganFile, slogan, new UTF8Encoding(false));
            var logoFull = hasLogo ? Path.GetFullPath(outro.LogoPath!) : null;
            var clipAudio = main.HasAudio;
            var args = BuildOutroClipArgs(logoFull, hasLogo && BrandOutro.IsGifFile(outro.LogoPath), main, clipAudio, encode, nvenc: !x264, font,
                company is null ? null : companyFile, slogan is null ? null : sloganFile, clip);
            var cacheDir = OutroCacheDir is { Length: > 0 } cd ? cd : null;
            var key = cacheDir is null ? null
                : ComputeOutroClipKey(args, PhotoStoryCutCache.SourceFingerprint(ffmpeg), logoFull, logoFull is null ? null : PhotoStoryCutCache.ContentFingerprint(logoFull),
                    font, PhotoStoryCutCache.SourceFingerprint(font), companyFile, company, sloganFile, slogan, clip);

            // ♻ 캐시 클립이 규격 비교에서 떨어지면(다른 본편 규격으로 만든 것이 아니라 손상 · 낡은 항목) 무효화하고 한 번 새로 만든다
            for (var attempt = 0; ; attempt++)
            {
                var restored = attempt == 0 && key is not null && PhotoStoryCutCache.TryRestoreVerified(cacheDir!, key, clip);
                if (!restored)
                {
                    var ran = await _run(ffmpeg, args, gt).ConfigureAwait(false);
                    if (gt.IsCancellationRequested) return Canceled();
                    if (!ran || !File.Exists(clip) || new FileInfo(clip).Length == 0) return Fail("아웃트로 클립 렌더 실패");
                }
                var spec = await SafeJoinProbeAsync(prober, ffmpeg, clip, gt).ConfigureAwait(false);
                if (gt.IsCancellationRequested) return Canceled();
                var why = spec is null ? "클립 프로브 실패" : OutroJoinMismatch(main, spec, clipAudio);
                if (why is null)
                {
                    if (restored) Interlocked.Increment(ref _outroCacheHits);
                    else if (key is not null && PhotoStoryCutCache.IsX264Bitstream(clip) == x264 && PhotoStoryCutCache.StoreVerified(cacheDir!, key, clip)) PhotoStoryCutCache.Trim(cacheDir!);
                    break;
                }
                if (!restored) return Fail("규격 불일치 — " + why);
                PhotoStoryCutCache.Invalidate(cacheDir!, key!);
                TryDelete(clip);
            }

            var total = (main.Frames + OutroFrames) / (double)MotionFilterCompiler.StandardFps;
            // ⚡ 26차 — 오디오는 클립 준비가 끝난 여기서 처음 기다린다(준비 단계가 오디오 마스터 꼬리와 겹친다). 오디오 대기 시간은 아웃트로 제한 시간에 넣지 않는다
            //    (종전: 오디오를 다 기다린 뒤에 제한 시간이 시작) — 대기 동안 타이머를 멈췄다가 남은 시간으로 다시 건다.
            string? audioPath = null;
            if (audioTask is not null)
            {
                if (gt.IsCancellationRequested) return Canceled();
                var spent = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
                if (timeout > TimeSpan.Zero) guard.CancelAfter(Timeout.InfiniteTimeSpan);
                (audioPath, _) = await audioTask.ConfigureAwait(false);
                if (ct.IsCancellationRequested) return Canceled();
                if (timeout > TimeSpan.Zero)
                {
                    var remaining = timeout - spent;
                    guard.CancelAfter(remaining > TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1));
                }
            }
            // 병렬 BGM 오디오(계획 = 본편 + 1.5초)는 무음 본편 + 허용오차 안일 때만 같은 실행에서 먹스 — 아니면 영상만 붙이고 호출자가 종전 직렬 믹스
            var muxAudio = audioPath is not null && !main.HasAudio && File.Exists(audioPath) && Math.Abs(total - audioPlannedSec) <= ParallelOutroAudioToleranceSec;
            File.WriteAllText(list, BuildConcatList([full, clip], [main.Frames / (double)MotionFilterCompiler.StandardFps, 0]), new UTF8Encoding(false));
            var joined = await _run(ffmpeg, BuildOutroJoinArgs(list, muxAudio ? audioPath : null, main.HasAudio, total, tmp), gt).ConfigureAwait(false);
            if (gt.IsCancellationRequested) return Canceled();
            if (!joined || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return Fail("결합(stream copy) 실패");

            var result = await SafeJoinProbeAsync(prober, ffmpeg, tmp, gt).ConfigureAwait(false);
            if (gt.IsCancellationRequested) return Canceled();
            if (result is null) return Fail("결합 결과 프로브 실패");
            if (result.Frames != main.Frames + OutroFrames || !result.PtsUniform) return Fail("결합 결과 PTS(" + result.Frames.ToString(CultureInfo.InvariantCulture) + "프레임)");
            if (result.Width != main.Width || result.Height != main.Height || !string.Equals(result.ExtradataHash, main.ExtradataHash, StringComparison.OrdinalIgnoreCase)) return Fail("결합 결과 코덱 설정");
            if (result.HasAudio != (muxAudio || main.HasAudio)) return Fail("결합 결과 오디오 스트림");
            File.Move(tmp, full, overwrite: true);
            Interlocked.Increment(ref _outroLosslessJoins);
            return new(BrandOutroOutcome.Appended, muxAudio);
        }
        catch (OperationCanceledException) when (gt.IsCancellationRequested) { return Canceled(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Program.Log("Stitch.BrandOutro", ex);
            return new(BrandOutroOutcome.Failed, false);
        }
        finally
        {
            TryDelete(tmp);   // 🧯 실패/시간 초과/취소 시 부분 산출물 잔존 방지
            for (var i = 0; i < 20 && File.Exists(tmp); i++)   // 강제 종료 직후 핸들 해제 지연 대비(최대 2초)
            {
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                TryDelete(tmp);
            }
            TryDelete(clip);
            for (var i = 0; i < 20 && File.Exists(clip); i++)
            {
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                TryDelete(clip);
            }
            TryDelete(list);
            TryDelete(companyFile);
            TryDelete(sloganFile);
        }
    }

    private static BrandOutroOutcome OutcomeOfCancel(CancellationToken user)
        => user.IsCancellationRequested ? BrandOutroOutcome.Canceled : BrandOutroOutcome.TimedOut;
}
