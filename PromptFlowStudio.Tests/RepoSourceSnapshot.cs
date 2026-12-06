using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Threading;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 테스트 어셈블리 공용 저장소 스냅샷 — 소스 트리 목록과 파일 본문을 프로세스당 1회만 읽어 모든 전수 스캔 테스트가 공유한다.
///   ▸ 트리 순회 1회: 빌드 산출물·VCS·에이전트 작업 폴더(<see cref="PrunedDirectories"/>)는 디렉터리 단위로 가지치기 —
///     기존 스캔처럼 수만 개의 bin/obj 파일을 나열한 뒤 경로 문자열로 걸러내지 않는다.
///   ▸ 본문 캐시: 같은 소스 파일을 여러 테스트가 읽어도 디스크 I/O 는 1회(<see cref="DiskReads"/> 로 검증 가능).
///   ▸ 저장소 밖(임시 폴더) 또는 가지치기된 폴더의 경로는 캐시하지 않고 디스크에서 직접 읽는다 — 테스트가 쓰고 다시 읽는 파일은 항상 최신.
///   ▸ 스캔 단언은 <see cref="AssertNoOffenders"/> 로 위반 전체를 한 번에 보고(첫 위반에서 멈추면 나머지가 다음 실행까지 숨는다).
/// </summary>
internal static class RepoSourceSnapshot
{
    /// <summary>순회에서 통째로 제외하는 디렉터리 이름(대소문자 무시) — 어느 깊이든 적용.</summary>
    public static readonly IReadOnlyList<string> PrunedDirectories = new[] { "bin", "obj", ".git", ".claude", "node_modules", "publish" };

    private static readonly Lazy<string> s_root = new(FindRoot, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<string[]> s_files = new(ScanTree, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly ConcurrentDictionary<string, Lazy<string>> s_text = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Lazy<string[]>> s_lines = new(StringComparer.OrdinalIgnoreCase);
    private static int s_diskReads, s_treeScans;

    /// <summary>레포 루트(<c>PromptFlowStudio/PromptFlowStudio.csproj</c> 를 가진 가장 가까운 상위 폴더).</summary>
    public static string Root => s_root.Value;

    /// <summary>캐시 미스로 실제 디스크에서 읽은 횟수 · 트리 순회 횟수(캐시 효과 검증용).</summary>
    public static int DiskReads => Volatile.Read(ref s_diskReads);
    public static int TreeScans => Volatile.Read(ref s_treeScans);

    /// <summary>가지치기 후 전체 파일(절대 경로 · 서수 정렬) — 1회 순회 결과.</summary>
    public static IReadOnlyList<string> AllFiles => s_files.Value;

    /// <summary>레포 전체에서 파일명 패턴(<c>*.cs</c> · <c>package.json</c>)에 맞는 파일.</summary>
    public static List<string> Files(string searchPattern) => Files(Root, searchPattern);

    /// <summary>
    /// <c>Directory.EnumerateFiles(directory, searchPattern, AllDirectories)</c> 의 캐시 대체 — <paramref name="directory"/> 이하만.
    /// 레포 밖이거나 가지치기된 폴더면 디스크를 직접 순회(캐시 없음).
    /// </summary>
    public static List<string> Files(string directory, string searchPattern)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(searchPattern);
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var result = new List<string>(256);
        if (!IsCacheable(dir + Path.DirectorySeparatorChar + "x"))
        {
            if (Directory.Exists(dir)) result.AddRange(Directory.EnumerateFiles(dir, searchPattern, SearchOption.AllDirectories));
            return result;
        }
        var prefix = dir + Path.DirectorySeparatorChar;
        var all = s_files.Value;
        for (var i = 0; i < all.Length; i++)
        {
            var f = all[i];
            if (!f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (FileSystemName.MatchesSimpleExpression(searchPattern, Path.GetFileName(f.AsSpan()), ignoreCase: true)) result.Add(f);
        }
        return result;
    }

    /// <summary>파일 본문 — 레포 소스는 1회만 읽어 공유, 그 외 경로는 매번 디스크.</summary>
    public static string Read(string path)
    {
        var full = Path.GetFullPath(path);
        if (!IsCacheable(full)) return File.ReadAllText(full);
        return s_text.GetOrAdd(full, static p => new Lazy<string>(() =>
        {
            Interlocked.Increment(ref s_diskReads);
            return File.ReadAllText(p);
        }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    /// <summary>레포 루트 기준 상대 경로 본문.</summary>
    public static string Read(params string[] relativeParts) => Read(Path.Combine(Root, Path.Combine(relativeParts)));

    /// <summary>줄 배열(<c>File.ReadAllLines</c> 와 같은 분할) — 본문 캐시 재사용. 반환 배열은 공유되므로 수정 금지.</summary>
    public static string[] ReadLines(string path)
    {
        var full = Path.GetFullPath(path);
        if (!IsCacheable(full)) return File.ReadAllLines(full);
        return s_lines.GetOrAdd(full, static p => new Lazy<string[]>(() =>
        {
            var lines = new List<string>(512);
            using var reader = new StringReader(Read(p));
            while (reader.ReadLine() is { } line) lines.Add(line);
            return lines.ToArray();
        }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    /// <summary>레포 루트 기준 상대 경로(메시지용 · <c>/</c> 구분).</summary>
    public static string Rel(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    /// <summary>전수 스캔 단언 — 위반이 하나라도 있으면 전체 목록(건수 포함)을 한 메시지로 보고.</summary>
    public static void AssertNoOffenders(IReadOnlyCollection<string> offenders, string what)
    {
        if (offenders.Count == 0) return;
        Xunit.Assert.Fail(what + " — 위반 " + offenders.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + "건:\n  " + string.Join("\n  ", offenders));
    }

    // 레포 안이면서 가지치기 폴더 밖인 경로만 캐시(불변 소스로 간주).
    private static bool IsCacheable(string fullPath)
    {
        var root = Root;
        if (fullPath.Length <= root.Length + 1 || !fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || fullPath[root.Length] != Path.DirectorySeparatorChar) return false;
        var rest = fullPath.AsSpan(root.Length + 1);
        while (true)
        {
            var sep = rest.IndexOf(Path.DirectorySeparatorChar);
            if (sep < 0) return true;   // 마지막 조각 = 파일명
            if (IsPruned(rest[..sep])) return false;
            rest = rest[(sep + 1)..];
        }
    }

    private static bool IsPruned(ReadOnlySpan<char> directoryName)
    {
        for (var i = 0; i < PrunedDirectories.Count; i++)
            if (directoryName.Equals(PrunedDirectories[i], StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "PromptFlowStudio", "PromptFlowStudio.csproj"))) return Path.TrimEndingDirectorySeparator(d.FullName);
        throw new DirectoryNotFoundException("레포 루트(PromptFlowStudio/PromptFlowStudio.csproj) 미발견");
    }

    private static string[] ScanTree()
    {
        Interlocked.Increment(ref s_treeScans);
        var files = new List<string>(8192);
        var stack = new Stack<string>();
        stack.Push(Root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                files.AddRange(Directory.EnumerateFiles(dir));
                foreach (var sub in Directory.EnumerateDirectories(dir))
                    if (!IsPruned(Path.GetFileName(sub.AsSpan()))) stack.Push(sub);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException) { }   // 잠긴/사라진 폴더는 건너뜀
        }
        var arr = files.ToArray();
        Array.Sort(arr, StringComparer.OrdinalIgnoreCase);
        return arr;
    }
}
