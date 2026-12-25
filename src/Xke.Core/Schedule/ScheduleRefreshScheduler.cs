using System.Globalization;
using Xke.Contracts.Models;
using Xke.Contracts.Responses;
using Xke.Storage;

namespace Xke.Core.Schedule;

public sealed class ScheduleRefreshScheduler
{
    private readonly IScheduleRefresh _refresh;
    private readonly TimeProvider _clock;
    private readonly Func<string, bool>? _hasLiveSession;
    private readonly ScheduleRefreshFeedback? _feedback;
    private string? _configuration;
    private PublishedState _state = new(null, 0, new(false, null, null, false, string.Empty));

    public ScheduleRefreshScheduler(IScheduleRefresh refresh, TimeProvider clock, Func<string, bool>? hasLiveSession = null,
        ScheduleRefreshFeedback? feedback = null)
    {
        _refresh = refresh;
        _clock = clock;
        _hasLiveSession = hasLiveSession;
        _feedback = feedback;
    }

    public ScheduleRefreshState State
    {
        get
        {
            var state = Volatile.Read(ref _state);
            return _feedback?.Reconcile(state.SessionId, state.FailureRevision, state.Value) ?? state.Value;
        }
    }

    public async Task RunDueAsync(string? sessionId, ScheduleSettingsDocument? settings, CancellationToken cancellationToken,
        XkeStudentStore? student = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || settings?.AutoRefreshEnabled != true)
        {
            if (settings?.AutoRefreshEnabled == false && _configuration is not null) student?.SaveRefreshCheckpoint(null);
            _configuration = null;
            Publish(sessionId, new(false, null, null, false, string.Empty));
            return;
        }
        var key = ConfigurationKey(sessionId, settings);
        var now = _clock.GetUtcNow();
        if (_configuration != key)
        {
            var saved = student?.LoadRefreshCheckpoint();
            var interval = settings.AutoRefreshMode == "interval";
            var matches = saved is not null && saved.Mode == settings.AutoRefreshMode &&
                (interval ? saved.IntervalHours == settings.AutoRefreshIntervalHours : saved.DailyTime == settings.AutoRefreshDailyTime);
            var due = matches ? saved!.NextRunAt : NextRun(settings, includeToday: true);
            // A restart can miss many intervals. Run at most once, never replay a backlog.
            if (!matches && due > now) SaveNext(student, settings, due);
            _configuration = key;
            Publish(sessionId, new(true, due, null, false, string.Empty));
        }
        // A successful manual challenge has already refreshed the timetable.
        // Clear stale login-required feedback without duplicating that school GET.
        if (State.RequiresLogin && _hasLiveSession?.Invoke(sessionId) == true)
            Publish(sessionId, State with { RequiresLogin = false, LastError = string.Empty });
        if (State.NextRunAt > now) return;

        var error = string.Empty;
        var requiresLogin = false;
        var previousFailure = _feedback?.Revision ?? 0;
        try { await _refresh.RefreshInBackgroundAsync(sessionId, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (ScheduleException ex) when (ex.StatusCode == 409)
        {
            _configuration = null;
            Publish(sessionId, new(false, null, State.LastRunAt, false, string.Empty));
            return;
        }
        catch (ScheduleException ex) when (ex.StatusCode == 401)
        {
            error = ex.Message;
            requiresLogin = true;
        }
        catch (Exception ex) { error = ex.Message; }
        var failure = _feedback?.Revision ?? 0;
        var next = NextRun(settings);
        Publish(sessionId, new(true, next, _clock.GetUtcNow(), requiresLogin, error),
            error.Length > 0 && failure > previousFailure ? failure : 0);
        SaveNext(student, settings, next);
    }

    private static void SaveNext(XkeStudentStore? student, ScheduleSettingsDocument settings, DateTimeOffset due)
        => student?.SaveRefreshCheckpoint(new(settings.AutoRefreshMode, settings.AutoRefreshDailyTime,
            settings.AutoRefreshIntervalHours, due));

    private void Publish(string? sessionId, ScheduleRefreshState state, long failureRevision = 0)
        => Volatile.Write(ref _state, new(sessionId, failureRevision, state));

    private sealed record PublishedState(string? SessionId, long FailureRevision, ScheduleRefreshState Value);

    internal static string ConfigurationKey(string sessionId, ScheduleSettingsDocument settings)
        => System.Text.Json.JsonSerializer.Serialize(new { sessionId, settings.AutoRefreshEnabled, settings.Source,
            settings.AcademicTerm, settings.AutoRefreshMode, settings.AutoRefreshDailyTime, settings.AutoRefreshIntervalHours });

    private DateTimeOffset NextRun(ScheduleSettingsDocument settings, bool includeToday = false)
    {
        if (settings.AutoRefreshMode == "interval")
        {
            return _clock.GetUtcNow().AddHours(settings.AutoRefreshIntervalHours);
        }
        var localNow = _clock.GetLocalNow();
        var time = TimeOnly.ParseExact(settings.AutoRefreshDailyTime, "HH:mm", CultureInfo.InvariantCulture);
        var target = localNow.Date.Add(time.ToTimeSpan());
        if (!includeToday && target <= localNow.DateTime) target = target.AddDays(1);
        return new DateTimeOffset(target, _clock.LocalTimeZone.GetUtcOffset(target));
    }
}
