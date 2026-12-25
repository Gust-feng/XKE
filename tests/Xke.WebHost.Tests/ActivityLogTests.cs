using System.Net;
using System.Net.Http.Json;
using Xke.Contracts.Api;
using Xke.Contracts.Responses;
using Xke.Storage;
using Xunit;

namespace Xke.WebHost.Tests;

public sealed class ActivityLogTests
{
    [Fact]
    public void Journal_IsLocalAccountScopedBoundedAndGroupsRepeatedBackgroundFailures()
    {
        using var temp = new TemporaryDirectory();
        var root = new XkeDataRoot(temp.RootPath);
        var first = root.ForStudent("synthetic-one");
        var other = root.ForStudent("synthetic-two");
        var now = DateTimeOffset.UtcNow;
        var journal = new XkeActivityLogStore(root);

        Assert.Empty(journal.Read(first));
        Assert.True(journal.TryRecord(first, ActivityKind.WeekUpdated, ActivityOrigin.OnDemand, "2026-2027-1", 16, now.AddDays(-100)));
        Assert.True(journal.TryRecord(first, ActivityKind.WeekUpdated, ActivityOrigin.Background, "2026-2027-1", 16, now));
        Assert.True(journal.TryRecord(first, ActivityKind.NetworkFailed, ActivityOrigin.Background, "do-not-store-token", 999, now.AddMinutes(1)));
        Assert.True(journal.TryRecord(first, ActivityKind.NetworkFailed, ActivityOrigin.Background, "do-not-store-token", 999, now.AddMinutes(2)));

        var reloaded = new XkeActivityLogStore(new XkeDataRoot(temp.RootPath)).Read(first);
        Assert.Equal(2, reloaded.Count);
        Assert.Equal((ActivityKind.NetworkFailed, 2), (reloaded[0].Kind, reloaded[0].Count));
        Assert.Equal("", reloaded[0].Term);
        Assert.Null(reloaded[0].Week);
        Assert.Equal(ActivityKind.WeekUpdated, reloaded[1].Kind);
        Assert.Empty(journal.Read(other));
        Assert.DoesNotContain("do-not-store-token", File.ReadAllText(Path.Combine(first.InfoDirectory, "activity_log.json")));
    }

    [Fact]
    public void Journal_BadStorageDoesNotReportSuccessfulRecordingOrOverwriteCorruption()
    {
        using var temp = new TemporaryDirectory();
        var root = new XkeDataRoot(temp.RootPath);
        var student = root.ForStudent("synthetic-account");
        Directory.CreateDirectory(student.InfoDirectory);
        var path = Path.Combine(student.InfoDirectory, "activity_log.json");
        File.WriteAllText(path, "{broken");
        var log = new XkeActivityLogStore(root);
        Assert.False(log.TryRecord(student, ActivityKind.AppStarted, ActivityOrigin.Startup));
        Assert.Equal("{broken", File.ReadAllText(path));
    }

    [Fact]
    public async Task ActivityEndpoint_RequiresDesktopProofAndActiveAccountAndShowsActualSavedSchedule()
    {
        using var web = new TemporaryWebRoot();
        using var temp = new TemporaryDirectory();
        await using var host = await WebHostTestServer.StartAsync(web, temp, hostMode: "desktop-webview",
            jwScheduleClient: new DefaultFakeJwScheduleClient());
        var client = host.Client;
        using (var noSession = await client.GetAsync("/api/activity-log"))
            Assert.Equal(HttpStatusCode.Unauthorized, noSession.StatusCode);

        using var login = await client.PostAsJsonAsync("/api/auth/login", new { user = "20260001", password = "synthetic-secret" });
        using var loginDoc = await WebHostTestJson.ReadJsonAsync(login);
        var challenge = WebHostTestJson.GetData(loginDoc).GetProperty("challenge_id").GetString();
        using var submit = await client.PostAsJsonAsync("/api/auth/captcha", new { challenge_id = challenge, captcha_code = "1234" });
        submit.EnsureSuccessStatusCode();
        using var authDoc = await WebHostTestJson.ReadJsonAsync(submit);
        var session = WebHostTestJson.GetData(authDoc).GetProperty("session_id").GetString()!;
        client.DefaultRequestHeaders.Add(SessionConstants.SessionHeaderName, session);
        using var response = await client.GetAsync("/api/activity-log");
        response.EnsureSuccessStatusCode();
        using var body = await WebHostTestJson.ReadJsonAsync(response);
        var rows = WebHostTestJson.GetData(body).EnumerateArray().ToArray();
        Assert.Contains(rows, e => e.GetProperty("kind").GetString() == "WeekUpdated");
        Assert.DoesNotContain("synthetic-secret", body.RootElement.GetRawText());
        client.DefaultRequestHeaders.Remove(LocalApiAccessPolicy.DesktopTokenHeaderName);
        using var noProof = await client.GetAsync("/api/activity-log");
        Assert.Equal(HttpStatusCode.Forbidden, noProof.StatusCode);
    }

    [Fact]
    public void Journal_PairsOnlySameExplicitRefreshAndPreservesOtherActions()
    {
        using var temp = new TemporaryDirectory();
        var root = new XkeDataRoot(temp.RootPath);
        var student = root.ForStudent("sample");
        var log = new XkeActivityLogStore(root);
        var now = DateTimeOffset.UtcNow;
        var first = Guid.NewGuid().ToString("D");
        var second = Guid.NewGuid().ToString("D");
        Assert.True(log.TryRecord(student, ActivityKind.SemesterUpdated, ActivityOrigin.OnDemand, "2026-2027-1", at: now, operationId: first));
        Assert.True(log.TryRecord(student, ActivityKind.WeekUpdated, ActivityOrigin.OnDemand, "2026-2027-1", 16, now.AddSeconds(13), first));
        Assert.True(log.TryRecord(student, ActivityKind.SemesterUpdated, ActivityOrigin.OnDemand, "2026-2027-1", at: now.AddSeconds(14), operationId: second));
        Assert.True(log.TryRecord(student, ActivityKind.WeekUpdated, ActivityOrigin.OnDemand, "2026-2027-1", 17, now.AddSeconds(14), Guid.NewGuid().ToString("D")));
        var rows = log.Read(student);
        Assert.Equal(3, rows.Count);
        var merged = Assert.Single(rows, e => e.Kind == ActivityKind.ScheduleSynced);
        Assert.Equal(16, merged.Week);
        Assert.Equal(now.AddSeconds(13), merged.At);
        Assert.Equal(1, merged.Count);
        Assert.Contains(rows, e => e.Kind == ActivityKind.SemesterUpdated && e.OperationId == second);
    }
}
