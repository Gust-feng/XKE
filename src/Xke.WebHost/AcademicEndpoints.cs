using Xke.Contracts.Api;
using Xke.Core.Academics;

namespace Xke.WebHost;

public static partial class XkeWebHostApplication
{
    private static void MapAcademicRoutes(WebApplication app)
    {
        var group = app.MapGroup("/api/academics");
        MapReport("/exams", AcademicReport.Exams);
        MapReport("/classroom-exams", AcademicReport.ClassroomExams);
        MapReport("/adjustments", AcademicReport.Adjustments);
        MapReport("/grades", AcademicReport.Grades);
        MapReport("/credits", AcademicReport.Credits);

        void MapReport(string path, AcademicReport report)
        {
            group.MapGet(path, async (AcademicRecordsService service, HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var session = context.Request.Headers[SessionConstants.SessionHeaderName].ToString();
                var result = await service.ReadAsync(session, report, ResolveQueryValue(context, "academic_term"), context.RequestAborted, report == AcademicReport.Adjustments &&
                    bool.TryParse(ResolveQueryValue(context, "refresh"), out var refresh) && refresh);
                return Ok("教务查询成功", result);
            });
        }
    }
}
