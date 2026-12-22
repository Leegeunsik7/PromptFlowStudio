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
        var fadeOutAt = (BrandOutro.DurationSec - BrandOutro.FadeSec).ToString("0.###", inv);
        var fade = BrandOutro.FadeSec.ToString("0.###", inv);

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
        f.Append("color=c=").Append(BrandOutro.BackgroundColor).Append(":s=").Append(w.ToString(inv)).Append('x').Append(h.ToString(inv))
         .Append(":r=").Append(r.ToString("0.###", inv)).Append(":d=").Append(dur).Append(",format=yuv420p[ob];");
        var cur = "ob";
        if (logoIdx > 0)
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

    private static BrandOutroOutcome OutcomeOfCancel(CancellationToken user)
        => user.IsCancellationRequested ? BrandOutroOutcome.Canceled : BrandOutroOutcome.TimedOut;
}
