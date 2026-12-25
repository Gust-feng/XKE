using Xke.Core.Academics;
using Xke.Core.Auth;
using Xke.Contracts.Models;
using Xke.Contracts.Responses;
using Xke.Storage;
using System.Net;
using Xke.Core.Schedule;
using Xunit;

namespace Xke.WebHost.Tests;

public sealed class AcademicTableParserTests
{
    private static string Table(string[] headers, params string[][] rows) =>
        "<table><thead><tr>" + string.Concat(headers.Select(h => "<th>" + h + "</th>")) +
        "</tr></thead><tbody>" + string.Concat(rows.Select(row =>
            "<tr>" + string.Concat(row.Select(c => "<td>" + c + "</td>")) + "</tr>")) + "</tbody></table>";

    [Fact]
    public async Task RecordsService_RejectsInactiveSessionAndRequiresExistingSchoolSession()
    {
        using var root = new TemporaryDirectory();
        var data = new XkeDataRoot(root.RootPath);
        var (sessionId, _) = data.Sessions().Create("synthetic-account", "synthetic-student", "protocol");
        string? active = null;
        var service = new AcademicRecordsService(data, () => active, _ => throw new InvalidOperationException("Must not open client"));
        var inactive = await Assert.ThrowsAsync<AuthException>(() => service.ReadAsync(sessionId, AcademicReport.Grades, "2026-2027-1", default));
        Assert.Equal(401, inactive.StatusCode);
        active = sessionId;
        var invalid = await Assert.ThrowsAsync<AcademicQueryException>(() => service.ReadAsync(sessionId, AcademicReport.Grades, "bad-term", default));
        Assert.Equal(400, invalid.StatusCode);
        var missing = await Assert.ThrowsAsync<AcademicQueryException>(() => service.ReadAsync(sessionId, AcademicReport.Grades, "2026-2027-1", default));
        Assert.Equal(428, missing.StatusCode);
    }

    [Fact]
    public async Task RecordsService_UsesOnlyFixedGetAndRejectsSwitchedAccount()
    {
        using var root = new TemporaryDirectory();
        var data = new XkeDataRoot(root.RootPath);
        var (sessionId, _) = data.Sessions().Create("synthetic-account", "synthetic-student", "protocol");
        data.JwSessions().Save(new JwSessionDocument
        {
            User = "synthetic-account",
            Cookies = [new JwSessionCookieDocument { Host = "jw.hnsoftedu.com", Name = "JSESSIONID", Value = "synthetic-cookie", Path = "/jsxsd" }]
        });
        string? active = sessionId;
        var switchOnRead = false;
        var requests = 0;
        var service = new AcademicRecordsService(data, () => active, stored =>
        {
            var handler = new AcademicHandler(request =>
            {
                requests++;
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/jsxsd/kscj/cjcx_list", request.RequestUri!.AbsolutePath);
                Assert.Contains("kksj=2026-2027-1", request.RequestUri.Query);
                if (switchOnRead) active = null;
                return Table(["开课学期", "课程名称", "成绩", "成绩标识", "学分", "绩点", "考试性质"],
                    ["2026-2027-1", "示例课", "90", "", "2", "4", "正常"]);
            });
            var client = new TraditionalJwClient(stored.User, "", "protocol", httpClient: new HttpClient(handler), ownsInjectedHttpClient: true);
            client.ImportStoredSession(stored);
            return client;
        });
        var grades = Assert.IsAssignableFrom<IReadOnlyList<GradeEntry>>(await service.ReadAsync(sessionId, AcademicReport.Grades, "2026-2027-1", default));
        Assert.Equal("90", Assert.Single(grades).Score);
        switchOnRead = true;
        var switched = await Assert.ThrowsAsync<AuthException>(() => service.ReadAsync(sessionId, AcademicReport.Grades, "2026-2027-1", default));
        Assert.Equal(409, switched.StatusCode);
        Assert.Equal(2, requests);
    }

    private sealed class AcademicHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(respond(request)), RequestMessage = request });
    }

    [Fact]
    public async Task DesktopAcademicEndpoint_RequiresSessionAndDisablesCaching()
    {
        using var webRoot = new TemporaryWebRoot();
        await using var server = await WebHostTestServer.StartAsync(webRoot, hostMode: "desktop-webview");
        using var response = await server.Client.GetAsync("/api/academics/grades?academic_term=2026-2027-1");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public void Exams_ValidEmptyIsDistinctFromMalformedPage()
    {
        string[] headers = ["课程名称", "考试时间", "考场", "考试场次", "校区", "座位号"];
        Assert.Empty(AcademicTableParser.Exams(Table(headers, ["未查询到数据"])));
        Assert.Throws<JwScheduleException>(() => AcademicTableParser.Exams(Table(["课程名称"], ["示例课"])));
        Assert.Throws<JwScheduleException>(() => AcademicTableParser.Exams(Table(headers, ["示例课", "10:00"])));
        var result = Assert.Single(AcademicTableParser.Exams(Table(headers, ["示例课", "08:00", "A101", "第一场", "示例校区", "5"])));
        Assert.Equal("A101", result.Room);
        Assert.Equal("5", result.Seat);
    }

    [Fact]
    public void Grades_RejectsWrongTerm()
    {
        string[] headers = ["开课学期", "课程名称", "成绩", "成绩标识", "学分", "绩点", "考试性质"];
        var html = Table(headers, ["2026-2027-1", "示例课", "90", "", "2", "4", "正常"]);
        Assert.Equal("90", Assert.Single(AcademicTableParser.Grades(html, "2026-2027-1")).Score);
        Assert.Throws<JwScheduleException>(() => AcademicTableParser.Grades(html, "2025-2026-2"));
    }

    [Fact]
    public void ClassroomExam_PreservesSchoolWeekAndPeriod()
    {
        string[] headers = ["学年学期", "课程名称", "考试时间", "考试教室", "考试类型", "考试周次", "考试星期", "考试节次"];
        var exam = Assert.Single(AcademicTableParser.ClassroomExams(Table(headers, ["2026-2027-1", "示例课", "", "A102", "考查", "12", "3", "5-6"]), "2026-2027-1"));
        Assert.Equal("12", exam.Week);
        Assert.Equal("5-6", exam.Periods);
    }

    [Fact]
    public void Adjustments_PreserveOriginalAndNewRooms()
    {
        string[] headers = ["课程名称", "调课类型", "状态", "调整周次", "调前时间", "调前地点", "调后周次", "调后时间", "调后地点"];
        var change = Assert.Single(AcademicTableParser.Adjustments(Table(headers, ["示例课", "部分调课", "通过", "3", "10102", "A101", "3", "10304", "B202"])));
        Assert.Equal("A101", change.BeforeRoom);
        Assert.Equal("B202", change.AfterRoom);
    }

    [Fact]
    public void Credits_PreserveCategoriesAndRejectMissingTable()
    {
        const string html = "<table id='mxh'><tr><td rowspan='1'>基础课（应修 10.5 / 已修 8）</td></tr></table>";
        var progress = Assert.Single(AcademicTableParser.Credits(html));
        Assert.Equal(10.5m, progress.Required);
        Assert.Equal(8m, progress.Earned);
        Assert.Throws<JwScheduleException>(() => AcademicTableParser.Credits("<table><tr><td>无数据</td></tr></table>"));
    }

    [Fact]
    public async Task DesktopAcademicCalendarEndpoint_IsRetired()
    {
        using var webRoot = new TemporaryWebRoot();
        await using var server = await WebHostTestServer.StartAsync(webRoot, hostMode: "desktop-webview");
        using var response = await server.Client.GetAsync("/api/academics/calendar?academic_term=2026-2027-1");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Adjustments_CacheSurvivesServiceRestartAndExpiredSchoolSessionAndRefreshesOnlyOnDemand()
    {
        using var root = new TemporaryDirectory();
        var data = new XkeDataRoot(root.RootPath);
        var (sessionId, _) = data.Sessions().Create("synthetic-account", "synthetic-student", "protocol");
        var (otherId, _) = data.Sessions().Create("other-account", "other-student", "protocol");
        data.JwSessions().Save(new JwSessionDocument
        {
            User = "synthetic-account",
            Cookies = [new JwSessionCookieDocument { Host = "jw.hnsoftedu.com", Name = "JSESSIONID", Value = "synthetic-cookie", Path = "/jsxsd" }]
        });
        string? active = sessionId;
        string[] headers = ["课程名称", "调课类型", "状态", "调整周次", "调前时间", "调前地点", "调后周次", "调后时间", "调后地点"];
        var html = Table(headers, ["示例课", "部分调课", "通过", "3", "10102", "A101", "3", "10304", "B202"]);
        var requests = 0;
        AcademicRecordsService Make() => new(data, () => active, stored =>
        {
            var client = new TraditionalJwClient(stored.User, "", "protocol", httpClient: new HttpClient(new AcademicHandler(_ =>
            {
                requests++;
                return html;
            })), ownsInjectedHttpClient: true);
            client.ImportStoredSession(stored);
            return client;
        });
        const string term = "2026-2027-1";
        var service = Make();
        var first = Assert.IsAssignableFrom<IReadOnlyList<ScheduleAdjustment>>(await service.ReadAsync(sessionId, AcademicReport.Adjustments, term, default));
        Assert.Equal("B202", Assert.Single(first).AfterRoom);
        Assert.Equal(1, requests);
        // Recreate the service (fresh process semantics); no school request on a cache hit.
        service = Make();
        var savedSession = data.JwSessions().Load("synthetic-account")!;
        data.JwSessions().Remove("synthetic-account");
        Assert.Equal("B202", Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ScheduleAdjustment>>(
            await service.ReadAsync(sessionId, AcademicReport.Adjustments, term, default))).AfterRoom);
        Assert.Equal(1, requests);
        var expired = await Assert.ThrowsAsync<AcademicQueryException>(() => service.ReadAsync(sessionId, AcademicReport.Adjustments, term, default, refresh: true));
        Assert.Equal(428, expired.StatusCode);
        data.JwSessions().Save(savedSession);
        html = "<html>暂时异常</html>";
        await Assert.ThrowsAsync<AcademicQueryException>(() => service.ReadAsync(sessionId, AcademicReport.Adjustments, term, default, refresh: true));
        Assert.Equal(2, requests);
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ScheduleAdjustment>>(
            await service.ReadAsync(sessionId, AcademicReport.Adjustments, term, default)));
        Assert.Equal(2, requests);
        html = Table(headers, ["未查询到数据"]);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<ScheduleAdjustment>>(
            await service.ReadAsync(sessionId, AcademicReport.Adjustments, term, default, refresh: true)));
        Assert.Equal(3, requests);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<ScheduleAdjustment>>(
            await Make().ReadAsync(sessionId, AcademicReport.Adjustments, term, default)));
        Assert.Equal(3, requests);
        // A valid empty result is cached; the other account cannot read it.
        active = otherId;
        var other = await Assert.ThrowsAsync<AcademicQueryException>(() => service.ReadAsync(otherId, AcademicReport.Adjustments, term, default));
        Assert.Equal(428, other.StatusCode);
        Assert.Equal(3, requests);
        Assert.Empty(new XkeActivityLogStore(data).Read(data.ForStudent("other-student")));
        Assert.Equal(2, new XkeActivityLogStore(data).Read(data.ForStudent("synthetic-student")).Count(e => e.Kind == ActivityKind.AdjustmentsUpdated));
        Assert.Null(new XkeAdjustmentCache(data.ForStudent("synthetic-student")).Read("2025-2026-2"));
    }
}
