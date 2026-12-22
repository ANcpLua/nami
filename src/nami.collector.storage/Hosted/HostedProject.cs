namespace Nami.Collector.Storage;

/// <summary>
///     One project of a hosted copy: its row, and what is counted for it in memory alone. The writer changes the counts of
///     the month inside its transactions; the rest changes on the threads of the requests, under the same lock.
/// </summary>
internal sealed class HostedProject
{
    /// <summary>A sender that is taken and refused in turns has one gap, not many, while the turns come this close.</summary>
    private const ulong SameGapNanos = 24UL * 3600 * 1_000_000_000;

    private readonly Lock _gate = new();
    private ProjectRow _row;

    internal HostedProject(ProjectRow row, IEnumerable<string> services, TimeProvider clock)
    {
        _row = row;
        Services = [.. services];
        Calls = new Allowance(HostedLimits.CallUnits, HostedLimits.CallUnitsAnHour, clock);
        Exports = new Allowance(HostedLimits.ExportUnits, HostedLimits.ExportUnitsAnHour, clock);
    }

    internal string Id => _row.ProjectId;

    /// <summary>The project's tool calls: a fifth of a unit each, one for a second of work, four for a megabyte answered.</summary>
    internal Allowance Calls { get; }

    /// <summary>The project's exports, those without a record included: one unit each and one for each 64 KiB.</summary>
    internal Allowance Exports { get; }

    /// <summary>Its calls wait for each other, not in front of everybody else's.</summary>
    internal Turns Turns { get; } = new(HostedLimits.CallsAtOnce);

    /// <summary>The services that sent telemetry. The writer alone reads and changes the set.</summary>
    internal HashSet<string> Services { get; }

    internal ProjectRow Row
    {
        get
        {
            lock (_gate) return _row;
        }
    }

    internal bool IsDeleting => Row.Deleting is not 0;

    internal void MarkDeleting()
    {
        lock (_gate) _row = _row with { Deleting = 1 };
    }

    internal void Used(ulong now)
    {
        lock (_gate)
        {
            if (now > _row.LastUsedUnixNano) _row = _row with { LastUsedUnixNano = now };
        }
    }

    /// <summary>The row after a write of so many records and bytes; the caller stores it and then calls <see cref="Commit" />.</summary>
    internal ProjectRow Charged(ulong now, int month, long records, long bytes)
    {
        lock (_gate)
        {
            var sameMonth = _row.UsageMonth == month;
            return _row with
            {
                LastUsedUnixNano = Math.Max(now, _row.LastUsedUnixNano),
                UsageMonth = month,
                MonthRecords = (sameMonth ? _row.MonthRecords : 0) + records,
                MonthBytes = (sameMonth ? _row.MonthBytes : 0) + bytes,
                RefusedUntilUnixNano = _row is { RefusedFromUnixNano: not 0, RefusedUntilUnixNano: 0 }
                    ? now
                    : _row.RefusedUntilUnixNano
            };
        }
    }

    internal void Commit(ProjectRow charged)
    {
        lock (_gate)
        {
            // A refusal that arrived meanwhile stands: only the counts and the end of the earlier gap are the writer's.
            _row = _row with
            {
                LastUsedUnixNano = Math.Max(charged.LastUsedUnixNano, _row.LastUsedUnixNano),
                UsageMonth = charged.UsageMonth,
                MonthRecords = charged.MonthRecords,
                MonthBytes = charged.MonthBytes,
                RefusedUntilUnixNano = _row.RefusedFromUnixNano == charged.RefusedFromUnixNano
                    ? charged.RefusedUntilUnixNano
                    : _row.RefusedUntilUnixNano
            };
        }
    }

    /// <summary>Remembers that telemetry was refused; true when a gap began that has to be stored.</summary>
    internal bool NoteRefused(ulong now, string reason)
    {
        lock (_gate)
        {
            if (_row is { RefusedFromUnixNano: not 0, RefusedUntilUnixNano: 0 }) return false;
            var goesOn = _row.RefusedFromUnixNano is not 0 && now - _row.RefusedUntilUnixNano < SameGapNanos;
            _row = _row with
            {
                RefusedFromUnixNano = goesOn ? _row.RefusedFromUnixNano : now,
                RefusedUntilUnixNano = 0,
                RefusedReason = reason
            };
            return true;
        }
    }
}
