using Xke.Contracts.Models;
using Xke.Contracts.Requests;
using Xke.Core.Schedule;
using Xke.Storage;
using Xunit;

namespace Xke.WebHost.Tests;

public sealed class ScheduleRefreshFeedbackTests
{
    private const string Term = "2026-2027-1";
    private const string Timeout = "传统教务请求超时。阶段=jw_main, timeout=15s, GET example.test/";

    [Theory]
    [InlineData("preferred")]
    [InlineData("cookie")]
    [InlineData("semester")]
    [InlineData("captcha")]
    public async Task ManualSuccessClearsTimeoutWithoutReschedulingOrAnotherSchoolRefresh(string route)
    {
        using var f = new Fixture();
        await f.FailBackground();
        var next = f.Scheduler.State.NextRunAt;
        var last = f.Scheduler.State.LastRunAt;
        f.Source.Error = null;
        if (route == "semester") await f.Service.FetchSemesterAsync(f.Session, Term);
        else if (route == "cookie") await f.Service.FetchCookieAsync(f.Session, new() { AcademicTerm = Term });
        else if (route == "captcha")
        {
            f.Client.Captcha = true;
            var challenge = await f.Service.FetchCookieAsync(f.Session, new() { AcademicTerm = Term });
            Assert.Equal(Timeout, f.Scheduler.State.LastError); // A challenge is not success.
            await f.Service.SubmitJwCaptchaAsync(f.Session, new() {
                ChallengeId = (string)challenge.Payload["challenge_id"]!, CaptchaCode = "2468" });
        }
        else await f.Service.FetchPreferredAsync(f.Session, new() { AcademicTerm = Term });

        Assert.Empty(f.Scheduler.State.LastError);
        Assert.False(f.Scheduler.State.RequiresLogin);
        Assert.Equal(next, f.Scheduler.State.NextRunAt);
        Assert.Equal(last, f.Scheduler.State.LastRunAt);
        var calls = f.Source.Calls;
        await f.Scheduler.RunDueAsync(f.Session, f.Settings.Schedule, default);
        Assert.Equal(calls, f.Source.Calls);
    }

    [Fact]
    public async Task LocalReadsAndOtherTermsDoNotDismissTheFailure()
    {
        using var f = new Fixture();
        await f.FailBackground();
        f.Service.LoadLocal(f.Session, "", "preferred", Term);
        Assert.Equal(Timeout, f.Scheduler.State.LastError);
        f.Source.Error = null;
        await f.Service.FetchPreferredAsync(f.Session, new() { AcademicTerm = "2025-2026-2" });
        await f.Service.FetchSemesterAsync(f.Session, "2025-2026-2");
        Assert.Equal(Timeout, f.Scheduler.State.LastError);
    }

    [Fact]
    public async Task FailedOrCancelledManualRefreshDoesNotDismissTheFailure()
    {
        using var f = new Fixture();
        await f.FailBackground();
        await Assert.ThrowsAsync<ScheduleException>(() => f.Service.FetchPreferredAsync(f.Session, new() { AcademicTerm = Term }));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Service.FetchPreferredAsync(f.Session, new() { AcademicTerm = Term }, cancelled.Token));
        Assert.Equal(Timeout, f.Scheduler.State.LastError);
    }

    [Fact]
    public async Task ManualSuccessBeforeSchedulerPublishesFailureStillWins()
    {
        using var f = new Fixture();
        var paused = new PausedFailure(f.Service);
        var scheduler = new ScheduleRefreshScheduler(paused, f.Clock, feedback: f.Service.RefreshFeedback);
        await scheduler.RunDueAsync(f.Session, f.Settings.Schedule, default);
        f.Clock.Advance(); f.Source.Error = new ScheduleException(504, Timeout);
        var background = scheduler.RunDueAsync(f.Session, f.Settings.Schedule, default);
        await paused.Failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        f.Source.Error = null;
        await f.Service.FetchPreferredAsync(f.Session, new() { AcademicTerm = Term });
        paused.Release.SetResult(); await background;
        Assert.Empty(scheduler.State.LastError);
        // A later failure with identical text is a new failure, not the recovered one.
        f.Source.Error = new ScheduleException(504, Timeout); f.Clock.Advance();
        await scheduler.RunDueAsync(f.Session, f.Settings.Schedule, default);
        Assert.Equal(Timeout, scheduler.State.LastError);
    }

    [Fact]
    public async Task RecoveryDoesNotCrossSessionsOrUnidentifiedTerms()
    {
        using var f = new Fixture();
        await f.FailBackground();
        f.Service.RefreshFeedback.Succeeded("other-session", Term);
        f.Service.RefreshFeedback.Succeeded(f.Session, "");
        Assert.Equal(Timeout, f.Scheduler.State.LastError);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TemporaryDirectory _temp = new();
        public Clock Clock { get; } = new();
        public Source Source { get; } = new();
        public Client Client { get; } = new();
        public AppSettingsDocument Settings { get; } = new() { Schedule = new() {
            AutoRefreshEnabled = true, AutoRefreshMode = "interval", AutoRefreshIntervalHours = 1 } };
        public string Session { get; }
        public ScheduleService Service { get; }
        public ScheduleRefreshScheduler Scheduler { get; }
        public Fixture()
        {
            var root = new XkeDataRoot(_temp.RootPath);
            root.Credentials().Save(new() { User = "synthetic", StudentId = "synthetic", Password = "synthetic-only" });
            var student = root.ForStudent("synthetic"); student.SavePreferences(Settings);
            Session = root.Sessions().Create("synthetic", "synthetic", "auto").SessionId;
            student.Schedules().SaveSourceSchedule(new() {
                ["term"] = new Dictionary<string, object?> { ["academic_term"] = Term },
                ["week_label"] = "第8周", ["rows"] = Array.Empty<object>(),
            }, new(), "jw_schedule", "第8周");
            Service = new(root, Client, new(), new ManualCaptchaSolver(), Source);
            Scheduler = new(Service, Clock, feedback: Service.RefreshFeedback);
        }
        public async Task FailBackground()
        {
            await Scheduler.RunDueAsync(Session, Settings.Schedule, default);
            Clock.Advance(); Source.Error = new ScheduleException(504, Timeout);
            await Scheduler.RunDueAsync(Session, Settings.Schedule, default);
            Assert.Equal(Timeout, Scheduler.State.LastError);
        }
        public void Dispose() { Service.Dispose(); _temp.Dispose(); }
    }

    private static JwScheduleFetchResult Result(string term)
    {
        var result = new DefaultFakeJwScheduleClient().BuildSnapshot("synthetic");
        result.RawPayload["term"] = new Dictionary<string, object?> { ["academic_term"] = term, ["label"] = term };
        return result;
    }
    private sealed class Source : IScheduleSnapshotSource
    {
        public Exception? Error;
        public int Calls;
        public Task<ScheduleSnapshotAttempt> FetchAsync(string studentId, ScheduleRequest request, CancellationToken token)
        {
            Calls++;
            if (Error is not null) throw Error;
            return Task.FromResult(new ScheduleSnapshotAttempt(Result(string.IsNullOrEmpty(request.AcademicTerm) ? Term : request.AcademicTerm), ""));
        }
        public Task<ScheduleSnapshotAttempt> FetchSemesterAsync(string studentId, string term, CancellationToken token)
            => FetchAsync(studentId, new() { AcademicTerm = term }, token);
    }
    private sealed class Client : IJwScheduleClient
    {
        public bool Captcha;
        public Task<JwScheduleFetchResult> FetchCookieAsync(string user, string password, string mode, ScheduleRequest request,
            CancellationToken token = default, string sessionId = "")
        {
            if (Captcha) throw new JwCaptchaRequiredException("synthetic captcha", "data:image/png;base64,AA==", 120,
                (_, _) => Task.FromResult(Result(request.AcademicTerm)));
            return Task.FromResult(Result(request.AcademicTerm));
        }
    }
    private sealed class PausedFailure(ScheduleService service) : IScheduleRefresh
    {
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task RefreshInBackgroundAsync(string sessionId, CancellationToken token)
        {
            try { await service.RefreshInBackgroundAsync(sessionId, token); }
            catch { Failed.TrySetResult(); await Release.Task.WaitAsync(token); throw; }
        }
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 16, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now += TimeSpan.FromHours(1);
    }
}
