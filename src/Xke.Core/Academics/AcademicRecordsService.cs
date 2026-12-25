using System.Text.RegularExpressions;
using Xke.Contracts.Models;
using Xke.Core.Auth;
using Xke.Core.Schedule;
using Xke.Storage;

namespace Xke.Core.Academics;

public enum AcademicReport { Exams, ClassroomExams, Adjustments, Grades, Credits }

public sealed class AcademicQueryException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>On-demand reads use an isolated copy of the active account's school session. No password login; only adjustments have an account/semester cache.</summary>
public sealed class AcademicRecordsService(XkeDataRoot data, Func<string?> activeSession,
    Func<JwSessionDocument, TraditionalJwClient>? openClient = null)
{
    private readonly SemaphoreSlim _adjustmentGate = new(1, 1);

    public async Task<object> ReadAsync(string sessionId, AcademicReport report, string term, CancellationToken token, bool refresh = false)
    {
        if (report != AcademicReport.Adjustments)
            return await ReadCoreAsync(sessionId, report, term, token, false).ConfigureAwait(false);
        await _adjustmentGate.WaitAsync(token).ConfigureAwait(false);
        try { return await ReadCoreAsync(sessionId, report, term, token, refresh).ConfigureAwait(false); }
        finally { _adjustmentGate.Release(); }
    }

    private async Task<object> ReadCoreAsync(string sessionId, AcademicReport report, string term, CancellationToken token, bool refresh)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || activeSession() != sessionId ||
            data.Sessions().Load(sessionId) is not { } session)
            throw new AuthException(401, "请先登录当前账号");
        if (report != AcademicReport.Credits && !Regex.IsMatch(term, @"\A[0-9]{4}-[0-9]{4}-[12]\z"))
            throw new AcademicQueryException(400, "请选择有效的学期");

        token.ThrowIfCancellationRequested();
        var student = data.ForStudent(string.IsNullOrWhiteSpace(session.StudentId) ? session.User : session.StudentId);
        var adjustmentCache = report == AcademicReport.Adjustments ? new XkeAdjustmentCache(student) : null;
        if (!refresh && adjustmentCache?.Read(term) is { } cached)
        {
            token.ThrowIfCancellationRequested();
            if (activeSession() != sessionId || data.Sessions().Load(sessionId) is null)
                throw new AuthException(409, "账号已切换，查询已取消");
            return cached;
        }

        var stored = data.JwSessions().Load(session.User);
        if (stored is null || stored.User != session.User || stored.Cookies.Count == 0) throw Expired();
        using var client = openClient?.Invoke(stored) ?? TraditionalJwClient.FromStoredSession(
            stored.User, string.Empty, stored, TraditionalJwOptions.FromDataRoot(data));
        try
        {
            var html = await client.FetchAcademicPageAsync(report, term, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (activeSession() != sessionId || data.Sessions().Load(sessionId) is null)
                throw new AuthException(409, "账号已切换，查询已取消");
            if (adjustmentCache is not null)
            {
                var adjusted = AcademicTableParser.Adjustments(html);
                token.ThrowIfCancellationRequested();
                if (activeSession() != sessionId || data.Sessions().Load(sessionId) is null)
                    throw new AuthException(409, "账号已切换，查询已取消");
                try { adjustmentCache.Save(term, adjusted); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw new AcademicQueryException(502, "调停课缓存无法保存"); }
                new XkeActivityLogStore(data).TryRecord(student, Xke.Contracts.Responses.ActivityKind.AdjustmentsUpdated, Xke.Contracts.Responses.ActivityOrigin.OnDemand, term);
                return adjusted;
            }
            return report switch
            {
                AcademicReport.Exams => AcademicTableParser.Exams(html),
                AcademicReport.ClassroomExams => AcademicTableParser.ClassroomExams(html, term),
                AcademicReport.Grades => AcademicTableParser.Grades(html, term),
                AcademicReport.Credits => AcademicTableParser.Credits(html),
                _ => throw new ArgumentOutOfRangeException(nameof(report)),
            };
        }
        catch (TraditionalJwSessionExpiredException) { throw Expired(); }
        catch (JwScheduleException ex) when (ex.StatusCode == 504) { throw new AcademicQueryException(504, "教务查询超时，请稍后重试"); }
        catch (JwScheduleException ex) { throw new AcademicQueryException(502, ex.Message); }
        catch (HttpRequestException) { throw new AcademicQueryException(502, "暂时无法连接教务系统"); }
    }

    private static AcademicQueryException Expired() => new(428, "教务会话已过期，请重新连接");
}
