using Xke.Core.Auth;
using Xke.Storage;

namespace Xke.WebHost;

public static partial class XkeWebHostApplication
{
    private static void MapActivityLogRoutes(WebApplication app)
    {
        app.MapGet("/api/activity-log", (AuthService auth, XkeDataRoot data, HttpContext context) =>
        {
            var session = ResolveSessionId(context);
            if (string.IsNullOrWhiteSpace(session) || session != auth.ActiveSessionId)
                throw new AuthException(401, "请先登录当前账号");
            var student = data.ForStudent(auth.ResolveSessionStudentId(session));
            try { return Ok("活动记录已读取", new XkeActivityLogStore(data).Read(student)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
            {
                return Error(StatusCodes.Status503ServiceUnavailable, "活动记录暂时无法读取");
            }
        });
    }
}
