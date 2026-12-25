using Xke.Contracts.Models;
using Xke.Core.Schedule;
using Xunit;

namespace Xke.WebHost.Tests;

public sealed class ScheduleRefreshSchedulerTests
{
    [Fact]
    public async Task IntervalSurvivesRestartAndDoesNotReuseAnotherStudentsCheckpoint()
    {
        using var data = new TemporaryDirectory();
        var root = new Xke.Storage.XkeDataRoot(data.RootPath);
        var student = root.ForStudent("A");
        var clock = new TestClock();
        var refresh = new RefreshClient();
        var settings = new ScheduleSettingsDocument { AutoRefreshEnabled = true, AutoRefreshMode = "interval", AutoRefreshIntervalHours = 4 };
        await new ScheduleRefreshScheduler(refresh, clock).RunDueAsync("session1", settings, default, student);
        clock.Advance(TimeSpan.FromHours(3));
        await new ScheduleRefreshScheduler(refresh, clock).RunDueAsync("session2", settings, default, student);
        clock.Advance(TimeSpan.FromHours(2));
        await new ScheduleRefreshScheduler(refresh, clock).RunDueAsync("other", settings, default, root.ForStudent("B"));
        Assert.Equal(0, refresh.Calls);
        await new ScheduleRefreshScheduler(refresh, clock).RunDueAsync("session3", settings, default, student);
        await new ScheduleRefreshScheduler(refresh, clock).RunDueAsync("session4", settings, default, student);
        Assert.Equal(1, refresh.Calls);
        Assert.DoesNotContain("session", File.ReadAllText(Path.Combine(student.InfoDirectory, "schedule_refresh.json")));
    }

    [Fact]
    public async Task LateDailyStartRunsOnceAndNeverReplaysSeveralDays()
    {
        using var data = new TemporaryDirectory();
        var student = new Xke.Storage.XkeDataRoot(data.RootPath).ForStudent("A");
        var clock = new TestClock();
        clock.Advance(TimeSpan.FromHours(2));
        var refresh = new RefreshClient();
        var settings = new ScheduleSettingsDocument { AutoRefreshEnabled = true, AutoRefreshMode = "daily", AutoRefreshDailyTime = "09:00" };
        await new ScheduleRefreshScheduler(refresh, clock).RunDueAsync("a", settings, default, student);
        await new ScheduleRefreshScheduler(refresh, clock).RunDueAsync("b", settings, default, student);
        Assert.Equal(1, refresh.Calls);
        clock.Advance(TimeSpan.FromDays(4));
        var scheduler = new ScheduleRefreshScheduler(refresh, clock);
        await scheduler.RunDueAsync("c", settings, default, student);
        Assert.Equal(2, refresh.Calls);
        await scheduler.RunDueAsync("c", new ScheduleSettingsDocument { AutoRefreshEnabled = false }, default, student);
        Assert.Null(student.LoadRefreshCheckpoint());
    }

    [Fact]
    public async Task IntervalScheduler_WaitsForConfiguredTimeAndStopsWhenDisabled()
    {
        var clock = new TestClock();
        var refresh = new RefreshClient();
        var scheduler = new ScheduleRefreshScheduler(refresh, clock);
        var settings = new ScheduleSettingsDocument { AutoRefreshEnabled = true, AutoRefreshMode = "interval", AutoRefreshIntervalHours = 7 };
        await scheduler.RunDueAsync("session", settings, default);
        Assert.Equal(0, refresh.Calls);
        Assert.Equal(clock.GetUtcNow().AddHours(7), scheduler.State.NextRunAt);
        clock.Advance(TimeSpan.FromHours(7));
        await scheduler.RunDueAsync("session", settings, default);
        Assert.Equal(1, refresh.Calls);
        Assert.Equal(clock.GetUtcNow().AddHours(7), scheduler.State.NextRunAt);
        await scheduler.RunDueAsync(null, settings, default);
        Assert.False(scheduler.State.Enabled);
    }

    [Fact]
    public async Task DailyScheduler_UsesLocalTimeAndPreservesLoginRequiredStatus()
    {
        var clock = new TestClock();
        var refresh = new RefreshClient { Expired = true };
        var scheduler = new ScheduleRefreshScheduler(refresh, clock);
        var settings = new ScheduleSettingsDocument { AutoRefreshEnabled = true, AutoRefreshMode = "daily", AutoRefreshDailyTime = "09:00" };
        await scheduler.RunDueAsync("session", settings, default);
        Assert.Equal(new DateTimeOffset(2026, 10, 7, 1, 0, 0, TimeSpan.Zero), scheduler.State.NextRunAt);
        clock.Advance(TimeSpan.FromHours(1));
        await scheduler.RunDueAsync("session", settings, default);
        Assert.Equal(1, refresh.Calls);
        Assert.True(scheduler.State.RequiresLogin);
        Assert.Equal(new DateTimeOffset(2026, 10, 8, 1, 0, 0, TimeSpan.Zero), scheduler.State.NextRunAt);
        await scheduler.RunDueAsync("session", settings, default);
        Assert.Equal(1, refresh.Calls);
    }

    [Fact]
    public async Task ManualRecoveryClearsStaleLoginFeedbackWithoutDuplicateRefresh()
    {
        var clock = new TestClock(); var refresh = new RefreshClient { Expired = true }; var connected = false;
        var scheduler = new ScheduleRefreshScheduler(refresh, clock, _ => connected);
        var settings = new ScheduleSettingsDocument { AutoRefreshEnabled = true, AutoRefreshMode = "interval", AutoRefreshIntervalHours = 1 };
        await scheduler.RunDueAsync("session", settings, default); clock.Advance(TimeSpan.FromHours(1));
        await scheduler.RunDueAsync("session", settings, default); Assert.True(scheduler.State.RequiresLogin);
        connected = true;
        await scheduler.RunDueAsync("session", settings, default);
        Assert.False(scheduler.State.RequiresLogin); Assert.Empty(scheduler.State.LastError); Assert.Equal(1, refresh.Calls);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 7, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("test-local", TimeSpan.FromHours(8), "test-local", "test-local");
        public void Advance(TimeSpan time) => _now += time;
    }

    private sealed class RefreshClient : IScheduleRefresh
    {
        public int Calls { get; private set; }
        public bool Expired { get; set; }
        public Task RefreshInBackgroundAsync(string sessionId, CancellationToken cancellationToken)
        {
            Calls++;
            if (Expired) throw new ScheduleException(401, "test-session-expired");
            return Task.CompletedTask;
        }
    }
}
