using Xke.Contracts.Responses;

namespace Xke.Core.Schedule;

/// <summary>
/// Recovery of the last background failure, ordered at the service's refresh gate rather than
/// at the scheduler's await continuation. No credentials or timetable data are retained here.
/// </summary>
public sealed class ScheduleRefreshFeedback
{
    private Failure? _failure;
    private long _revision;

    public long Revision => Volatile.Read(ref _failure)?.Revision ?? 0;

    public void Failed(string sessionId, string academicTerm)
        => Volatile.Write(ref _failure, new(Interlocked.Increment(ref _revision), sessionId, academicTerm, false));

    public void Succeeded(string sessionId, string academicTerm)
    {
        var failure = Volatile.Read(ref _failure);
        if (failure is null || failure.SessionId != sessionId || string.IsNullOrWhiteSpace(academicTerm)
            || failure.AcademicTerm != academicTerm) return;
        Interlocked.CompareExchange(ref _failure, failure with { Recovered = true }, failure);
    }

    public ScheduleRefreshState Reconcile(string? sessionId, long failureRevision, ScheduleRefreshState state)
    {
        var failure = Volatile.Read(ref _failure);
        return state.Enabled && failure is { Recovered: true } && failure.SessionId == sessionId
            && failure.Revision == failureRevision
            ? state with { LastError = string.Empty, RequiresLogin = false }
            : state;
    }

    private sealed record Failure(long Revision, string SessionId, string AcademicTerm, bool Recovered);
}
