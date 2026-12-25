using System.Text.Json;
using System.Text.RegularExpressions;
using Xke.Contracts.Responses;

namespace Xke.Storage;

/// <summary>One successful, normalized adjustment report per student and semester.</summary>
public sealed class XkeAdjustmentCache(XkeStudentStore student)
{
    private sealed record Snapshot(string AcademicTerm, DateTimeOffset UpdatedAt, ScheduleAdjustment[] Rows);

    private string PathFor(string term) =>
        Regex.IsMatch(term, @"\A[0-9]{4}-[0-9]{4}-[12]\z")
            ? Path.Combine(student.InfoDirectory, "academics", term, "adjustments.json")
            : throw new ArgumentException("Invalid academic term.", nameof(term));

    public ScheduleAdjustment[]? Read(string term)
    {
        var path = PathFor(term);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024) return null;
            var doc = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path));
            return doc is { Rows: not null } && doc.AcademicTerm == term &&
                doc.UpdatedAt != default && doc.Rows.All(r => r is not null && !string.IsNullOrWhiteSpace(r.Course) && r.Kind is not null && r.Status is not null && r.Weeks is not null
                    && r.BeforeTime is not null && r.BeforeRoom is not null && r.AfterWeeks is not null && r.AfterTime is not null && r.AfterRoom is not null)
                ? doc.Rows : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save(string term, IReadOnlyList<ScheduleAdjustment> rows)
    {
        var doc = new Snapshot(term, DateTimeOffset.UtcNow, rows.ToArray());
        var serialized = JsonSerializer.Serialize(doc);
        if (System.Text.Encoding.UTF8.GetByteCount(serialized) > 4 * 1024 * 1024)
            throw new IOException("调停课缓存过大");
        AtomicFile.WriteText(PathFor(term), serialized);
    }
}