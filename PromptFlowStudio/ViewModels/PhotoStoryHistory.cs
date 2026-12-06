using System;
using System.Collections.Generic;

namespace PromptFlowStudio.ViewModels;

/// <summary>
/// [PromptFlowStudio] ↩ 포토 스토리 실행 취소/다시 실행 히스토리 — 불변 상태 스냅샷(한 줄 JSON 문자열) 스택.
///   ▸ 실행 취소 최대 <see cref="MaxSteps"/>단계(넘치면 가장 오래된 것부터 버림) · 새 편집이 들어오면 다시 실행 스택은 비운다.
///   ▸ 스냅샷은 문자열이라 한 번 넣으면 바뀌지 않는다 — 복원은 항상 새 객체를 만든다(뷰모델이 역직렬화).
///   ▸ 직전 확정 상태와 같은 스냅샷은 기록하지 않는다(값이 안 바뀐 알림으로 단계가 소모되지 않게).
/// 스레드 안전하지 않다 — UI 스레드(뷰모델 편집 메서드)에서만 호출.
/// </summary>
public sealed class PhotoStoryHistory
{
    public const int MaxSteps = 30;

    private readonly List<string> _undo = new(MaxSteps + 1);
    private readonly List<string> _redo = new(MaxSteps + 1);
    private string _current;

    public PhotoStoryHistory(string initial) => _current = initial ?? throw new ArgumentNullException(nameof(initial));

    /// <summary>현재 확정 상태 스냅샷.</summary>
    public string Current => _current;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>새 상태 확정 — 직전과 다를 때만 직전 상태를 실행 취소 스택에 쌓는다. 반환 = 기록 여부.</summary>
    public bool Commit(string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.Equals(state, _current, StringComparison.Ordinal)) return false;
        _undo.Add(_current);
        if (_undo.Count > MaxSteps) _undo.RemoveAt(0);
        _redo.Clear();
        _current = state;
        return true;
    }

    /// <summary>↩ 실행 취소 — 되돌아갈 상태 스냅샷(없으면 null).</summary>
    public string? Undo()
    {
        if (_undo.Count == 0) return null;
        _redo.Add(_current);
        _current = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        return _current;
    }

    /// <summary>↪ 다시 실행 — 다시 적용할 상태 스냅샷(없으면 null).</summary>
    public string? Redo()
    {
        if (_redo.Count == 0) return null;
        _undo.Add(_current);
        if (_undo.Count > MaxSteps) _undo.RemoveAt(0);
        _current = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        return _current;
    }

    /// <summary>히스토리 초기화(기준 상태만 남김).</summary>
    public void Reset(string state)
    {
        _current = state ?? throw new ArgumentNullException(nameof(state));
        _undo.Clear();
        _redo.Clear();
    }
}
