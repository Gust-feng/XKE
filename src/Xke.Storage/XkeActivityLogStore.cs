using System.Text.Json;
using System.Text.RegularExpressions;
using Xke.Contracts.Responses;

namespace Xke.Storage;

/// <summary>Bounded, local, student-scoped records of actual application actions. Never stores arbitrary messages or credentials.</summary>
public sealed class XkeActivityLogStore(XkeDataRoot root)
{
    private const int MaxEntries = 1000;
    private const int MaxFileBytes = 1024 * 1024;
    private static string PathFor(XkeStudentStore student) => Path.Combine(student.InfoDirectory, "activity_log.json");

    public IReadOnlyList<ActivityLogEntry> Read(XkeStudentStore student)
    {
        lock (root.ActivityLogGate)
            return Load(PathFor(student)).OrderByDescending(e => e.At).ToArray();
    }

    public bool TryRecordSession(string sessionId, ActivityKind kind, ActivityOrigin origin,
        string term = "", int? week = null, DateTimeOffset? at = null, string? operationId = null)
    {
        try
        {
            var session = root.Sessions().Load(sessionId);
            if (session is null) return false;
            return TryRecord(root.ForStudent(string.IsNullOrWhiteSpace(session.StudentId) ? session.User : session.StudentId),
                kind, origin, term, week, at, operationId);
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { return false; }
    }

    public bool TryRecord(XkeStudentStore student, ActivityKind kind, ActivityOrigin origin,
        string term = "", int? week = null, DateTimeOffset? at = null, string? operationId = null)
    {
        if (!Enum.IsDefined(kind) || !Enum.IsDefined(origin)) return false;
        var timestamp = (at ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var safeTerm = Regex.IsMatch(term ?? "", @"\A[0-9]{4}-[0-9]{4}-[12]\z") ? term! : "";
        var safeWeek = week is >= 1 and <= 60 ? week : null;
        var op = Guid.TryParseExact(operationId, "D", out var guid) ? guid.ToString("D") : null;
        // Time and fixed identifiers only; a bad logging disk must never fail the timetable or network operation.
        try
        {
            lock (root.ActivityLogGate)
            {
                var path = PathFor(student);
                var entries = Load(path).Where(e => e.At >= timestamp.AddDays(-90)).OrderBy(e => e.At).ToList();
                var entry = new ActivityLogEntry(timestamp, kind, origin, safeTerm, safeWeek, OperationId: op);
                // Only pair two successful pieces of the same explicit user refresh, not unrelated actions.
                var paired = op is not null && origin == ActivityOrigin.OnDemand && (kind is ActivityKind.WeekUpdated or ActivityKind.SemesterUpdated)
                    ? entries.FindIndex(e => e.OperationId == op && e.Origin == origin && e.Term == safeTerm
                        && ((kind == ActivityKind.WeekUpdated && e.Kind == ActivityKind.SemesterUpdated)
                            || (kind == ActivityKind.SemesterUpdated && e.Kind == ActivityKind.WeekUpdated))) : -1;
                var last = entries.LastOrDefault();
                if (paired >= 0)
                {
                    var previous = entries[paired];
                    entries[paired] = entry with { Kind = ActivityKind.ScheduleSynced, Week = safeWeek ?? previous.Week };
                }
                else if (origin == ActivityOrigin.Background &&
                    kind is ActivityKind.ScheduleFailed or ActivityKind.ScheduleNeedsLogin or ActivityKind.NetworkFailed &&
                    last is not null && last.Kind == kind && last.Origin == origin && last.Term == safeTerm &&
                    last.Week == safeWeek && timestamp >= last.At && timestamp - last.At <= TimeSpan.FromMinutes(30)
                    && last.At.ToLocalTime().Date == timestamp.ToLocalTime().Date)
                {
                    entries[^1] = last with { At = timestamp, Count = Math.Min(9999, last.Count + 1) };
                }
                else entries.Add(entry);
                var retained = entries.OrderBy(e => e.At).TakeLast(MaxEntries).ToArray();
                AtomicFile.WriteText(path, JsonSerializer.Serialize(retained));
                return true;
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { return false; }
    }

    private static List<ActivityLogEntry> Load(string path)
    {
        if (!File.Exists(path)) return [];
        if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException("活动记录过大");
        var entries = JsonSerializer.Deserialize<List<ActivityLogEntry>>(File.ReadAllText(path))
            ?? throw new InvalidDataException("活动记录格式无效");
        if (entries.Any(e => e is null || !Enum.IsDefined(e.Kind) || !Enum.IsDefined(e.Origin)
            || e.At == default || e.Count is < 1 or > 9999 || e.Term is null || e.Term.Length > 11
            || (e.Term.Length > 0 && !Regex.IsMatch(e.Term, @"\A[0-9]{4}-[0-9]{4}-[12]\z"))
            || e.Week is < 1 or > 60 || (e.OperationId is not null && !Guid.TryParseExact(e.OperationId, "D", out _))))
            throw new InvalidDataException("活动记录格式无效");
        return entries;
    }

    private static bool IsStorageFailure(Exception ex)
        => ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException;
}
