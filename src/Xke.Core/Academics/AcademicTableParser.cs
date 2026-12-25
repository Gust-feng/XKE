using System.Globalization;
using System.Text.RegularExpressions;
using Xke.Contracts.Responses;
using Xke.Core.Schedule;

namespace Xke.Core.Academics;

public static class AcademicTableParser
{
    public static IReadOnlyList<ExamEntry> Exams(string html)
        => Rows(html, ["课程名称", "考试时间", "考场", "考试场次", "校区", "座位号"])
            .Select(r => new ExamEntry(r["课程名称"], r["考试时间"], r["考场"], r["考试场次"],
                r["校区"], r["座位号"], "", "", "")).ToArray();

    public static IReadOnlyList<ExamEntry> ClassroomExams(string html, string term)
        => Rows(html, ["学年学期", "课程名称", "考试时间", "考试教室", "考试类型", "考试周次", "考试星期", "考试节次"])
            .Select(r =>
            {
                CheckTerm(r["学年学期"], term);
                return new ExamEntry(r["课程名称"], r["考试时间"], r["考试教室"], r["考试类型"],
                    "", "", r["考试周次"], r["考试星期"], r["考试节次"]);
            }).ToArray();

    public static IReadOnlyList<ScheduleAdjustment> Adjustments(string html)
        => Rows(html, ["课程名称", "调课类型", "状态", "调整周次", "调前时间", "调前地点", "调后周次", "调后时间", "调后地点"])
            .Select(r => new ScheduleAdjustment(r["课程名称"], r["调课类型"], r["状态"], r["调整周次"],
                r["调前时间"], r["调前地点"], r["调后周次"], r["调后时间"], r["调后地点"])).ToArray();

    public static IReadOnlyList<GradeEntry> Grades(string html, string term)
        => Rows(html, ["开课学期", "课程名称", "成绩", "成绩标识", "学分", "绩点", "考试性质"])
            .Select(r =>
            {
                CheckTerm(r["开课学期"], term);
                return new GradeEntry(r["课程名称"], r["成绩"], r["成绩标识"], r["学分"], r["绩点"], r["考试性质"]);
            }).ToArray();

    public static IReadOnlyList<CreditProgress> Credits(string html)
    {
        JwHtml.EnsureAuthenticated(html);
        using var document = JwHtml.Parse(html);
        // The outer table repeats the plan. Only the personal detail table contains the category totals.
        var table = document.QuerySelector("table#mxh") ?? throw UnexpectedTable();
        var groups = new List<CreditProgress>();
        foreach (var cell in table.QuerySelectorAll("td[rowspan]"))
        {
            var value = JwHtml.Text(cell);
            if (!value.Contains("应修")) continue;
            var match = Regex.Match(value, @"^(.+?)\s*[(（]\s*应修\s*([0-9.]+)\s*/\s*已修\s*([0-9.]+)\s*[)）]$");
            if (!match.Success ||
                !decimal.TryParse(match.Groups[2].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var required) ||
                !decimal.TryParse(match.Groups[3].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var earned))
                throw UnexpectedTable();
            groups.Add(new(match.Groups[1].Value.Trim(), required, earned));
        }
        return groups.Count == 0 ? throw UnexpectedTable() : groups;
    }

    private static IEnumerable<Dictionary<string, string>> Rows(string html, string[] fields)
    {
        JwHtml.EnsureAuthenticated(html);
        using var document = JwHtml.Parse(html);
        foreach (var table in document.QuerySelectorAll("table"))
        {
            var headers = table.QuerySelectorAll("th").Select(h => Regex.Replace(JwHtml.Text(h), @"\s", "")).ToArray();
            if (!fields.All(field => headers.Count(name => name == field) == 1)) continue;
            var columns = fields.ToDictionary(field => field, field => Array.IndexOf(headers, field));
            var found = false;
            foreach (var row in table.QuerySelectorAll("tr"))
            {
                var cells = row.Children.Where(c => c.LocalName == "td").ToArray();
                if (cells.Length == 0) continue;
                if (!found && cells.Length == 1 && JwHtml.Text(cells[0]).Contains("未查询到数据")) yield break;
                if (cells.Length != headers.Length) throw UnexpectedTable();
                var data = columns.ToDictionary(pair => pair.Key, pair => JwHtml.Text(cells[pair.Value]));
                if (data["课程名称"].Length == 0) throw UnexpectedTable();
                found = true;
                yield return data;
            }
            if (found) yield break;
        }
        throw UnexpectedTable();
    }

    private static void CheckTerm(string actual, string requested)
    {
        if (actual != requested) throw new JwScheduleException("学校返回的学期与所选学期不一致", 502);
    }

    private static JwScheduleException UnexpectedTable() => new("暂时无法识别学校返回的表格，请稍后重试", 502);
}
