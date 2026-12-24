using System.Globalization;
using Portico.Windows.Models;

namespace Portico.Windows.Dialogs;

internal sealed class ApprovalCountdownState
{
    public double TotalSecs { get; init; }
    public DateTimeOffset DeadlineUtc { get; set; }
    public bool IsPaused { get; set; }
    public double PausedRemainingSecs { get; set; }
}

/// <summary>
/// Manages the approval queue, selection navigation, and per-approval STG L2 countdown
/// pause/resume state for <see cref="ApprovalPopupWindow"/>.
/// </summary>
internal sealed class ApprovalPopupQueueController
{
    private readonly List<ApprovalRecord> _items = new();
    private readonly Dictionary<string, ApprovalCountdownState> _countdowns = new(StringComparer.Ordinal);
    private int _currentIndex = -1;
    private int _externalRemainingCount = 1;

    public IReadOnlyList<ApprovalRecord> Items => _items;
    public int Count => _items.Count;
    public int CurrentIndex => _currentIndex;
    public bool CanNavigate => _items.Count > 1;
    public int DisplayCount => Math.Max(_items.Count, _externalRemainingCount);
    public ApprovalRecord? Current => _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex] : null;
    public bool CanMovePrevious => _items.Count > 1 && _currentIndex > 0;
    public bool CanMoveNext => _items.Count > 1 && _currentIndex >= 0 && _currentIndex < _items.Count - 1;

    public ApprovalRecord SetSingle(ApprovalRecord record, int externalRemainingCount = 1)
    {
        ArgumentNullException.ThrowIfNull(record);

        bool sameId = _items.Count == 1 && string.Equals(_items[0].Id, record.Id, StringComparison.Ordinal);
        _items.Clear();
        _items.Add(record);
        _currentIndex = 0;
        _externalRemainingCount = Math.Max(1, externalRemainingCount);

        if (!sameId)
            PruneStaleCountdowns();

        return record;
    }

    public ApprovalRecord? SetQueue(IEnumerable<ApprovalRecord> records, string? selectApprovalId = null)
    {
        ArgumentNullException.ThrowIfNull(records);

        string? previousId = Current?.Id;
        var deduped = new List<ApprovalRecord>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rec in records)
        {
            if (rec is null) continue;
            string key = string.IsNullOrWhiteSpace(rec.Id) ? Guid.NewGuid().ToString("N") : rec.Id;
            if (seenIds.Add(key))
                deduped.Add(rec);
        }

        _items.Clear();
        _items.AddRange(deduped);
        _externalRemainingCount = Math.Max(1, _items.Count);

        if (_items.Count == 0)
        {
            _currentIndex = -1;
            _countdowns.Clear();
            return null;
        }

        int resolvedIndex = -1;
        if (!string.IsNullOrWhiteSpace(selectApprovalId))
            resolvedIndex = _items.FindIndex(r => string.Equals(r.Id, selectApprovalId, StringComparison.Ordinal));
        if (resolvedIndex < 0 && !string.IsNullOrWhiteSpace(previousId))
            resolvedIndex = _items.FindIndex(r => string.Equals(r.Id, previousId, StringComparison.Ordinal));
        _currentIndex = resolvedIndex >= 0 ? resolvedIndex : 0;

        PruneStaleCountdowns();
        return Current;
    }

    public ApprovalRecord Enqueue(ApprovalRecord record, bool focusNew = false)
    {
        ArgumentNullException.ThrowIfNull(record);

        int existingIdx = string.IsNullOrWhiteSpace(record.Id)
            ? -1
            : _items.FindIndex(r => string.Equals(r.Id, record.Id, StringComparison.Ordinal));

        if (existingIdx >= 0)
        {
            _items[existingIdx] = record;
            if (focusNew || _currentIndex < 0)
                _currentIndex = existingIdx;
        }
        else
        {
            _items.Add(record);
            if (focusNew || _currentIndex < 0)
                _currentIndex = _items.Count - 1;
        }

        _externalRemainingCount = Math.Max(_externalRemainingCount, _items.Count);
        return Current!;
    }

    public ApprovalRecord? MovePrevious()
    {
        if (!CanMovePrevious)
            return null;
        _currentIndex--;
        return Current;
    }

    public ApprovalRecord? MoveNext()
    {
        if (!CanMoveNext)
            return null;
        _currentIndex++;
        return Current;
    }

    public ApprovalRecord? Remove(string approvalId)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
            return Current;

        _countdowns.Remove(approvalId);
        int idx = _items.FindIndex(r => string.Equals(r.Id, approvalId, StringComparison.Ordinal));
        if (idx < 0)
            return Current;

        _items.RemoveAt(idx);
        _externalRemainingCount = Math.Max(0, _items.Count);

        if (_items.Count == 0)
        {
            _currentIndex = -1;
            return null;
        }

        if (_currentIndex >= _items.Count)
            _currentIndex = _items.Count - 1;
        else if (idx < _currentIndex)
            _currentIndex--;

        return Current;
    }

    public string FormatQueueBadgeText()
    {
        if (CanNavigate)
            return $"{_currentIndex + 1} / {_items.Count}";
        if (DisplayCount > 1)
            return $"待审 {DisplayCount}";
        return "";
    }

    public ApprovalCountdownState EnsureCountdownState(ApprovalRecord rec, DateTimeOffset nowUtc)
    {
        if (!string.IsNullOrWhiteSpace(rec.Id) && _countdowns.TryGetValue(rec.Id, out var existing))
            return existing;

        double totalSecs = Math.Max(1.0, rec.CountdownSecs ?? 0);
        DateTimeOffset deadline;
        if (!string.IsNullOrWhiteSpace(rec.CreatedAt) &&
            DateTimeOffset.TryParse(
                rec.CreatedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var createdAt))
        {
            deadline = createdAt.AddSeconds(totalSecs);
        }
        else
        {
            deadline = nowUtc.AddSeconds(totalSecs);
        }

        var state = new ApprovalCountdownState
        {
            TotalSecs = totalSecs,
            DeadlineUtc = deadline,
            IsPaused = false,
            PausedRemainingSecs = Math.Clamp((deadline - nowUtc).TotalSeconds, 0.0, totalSecs)
        };

        if (!string.IsNullOrWhiteSpace(rec.Id))
            _countdowns[rec.Id] = state;

        return state;
    }

    public bool IsCountdownPaused(string? approvalId)
        => !string.IsNullOrWhiteSpace(approvalId)
           && _countdowns.TryGetValue(approvalId, out var state)
           && state.IsPaused;

    public double GetRemainingSeconds(ApprovalCountdownState state, DateTimeOffset nowUtc)
    {
        if (state.IsPaused)
            return Math.Clamp(state.PausedRemainingSecs, 0.0, state.TotalSecs);

        double remaining = (state.DeadlineUtc - nowUtc).TotalSeconds;
        return Math.Clamp(remaining, 0.0, state.TotalSecs);
    }

    public double GetProgressPercent(ApprovalCountdownState state, DateTimeOffset nowUtc)
    {
        if (state.TotalSecs <= 0)
            return 0.0;
        return Math.Clamp((GetRemainingSeconds(state, nowUtc) / state.TotalSecs) * 100.0, 0.0, 100.0);
    }

    public ApprovalCountdownState? PauseCountdown(string approvalId, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(approvalId) || !_countdowns.TryGetValue(approvalId, out var state))
            return null;

        if (!state.IsPaused)
        {
            state.PausedRemainingSecs = GetRemainingSeconds(state, nowUtc);
            state.IsPaused = true;
        }
        return state;
    }

    public ApprovalCountdownState? ResumeCountdown(string approvalId, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(approvalId) || !_countdowns.TryGetValue(approvalId, out var state))
            return null;

        if (state.IsPaused)
        {
            double remaining = Math.Clamp(state.PausedRemainingSecs, 0.0, state.TotalSecs);
            state.DeadlineUtc = nowUtc.AddSeconds(remaining);
            state.IsPaused = false;
        }
        return state;
    }

    private void PruneStaleCountdowns()
    {
        var activeIds = new HashSet<string>(_items.Select(i => i.Id).Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.Ordinal);
        foreach (var staleKey in _countdowns.Keys.Where(k => !activeIds.Contains(k)).ToList())
            _countdowns.Remove(staleKey);
    }
}
