using System.Text.Json.Serialization;

namespace Xke.Contracts.Responses;

[JsonConverter(typeof(JsonStringEnumConverter<ActivityKind>))]
public enum ActivityKind
{
    AppStarted, WeekUpdated, SemesterUpdated, ScheduleFailed, ScheduleNeedsLogin,
    NetworkRestored, NetworkOnline, NetworkDisconnected, NetworkDisconnectRequested, NetworkFailed, LessonReminder, ScheduleSynced, AdjustmentsUpdated
}

[JsonConverter(typeof(JsonStringEnumConverter<ActivityOrigin>))]
public enum ActivityOrigin { Startup, OnDemand, Background }

public sealed record ActivityLogEntry(
    [property: JsonPropertyName("at")] DateTimeOffset At,
    [property: JsonPropertyName("kind")] ActivityKind Kind,
    [property: JsonPropertyName("origin")] ActivityOrigin Origin,
    [property: JsonPropertyName("term")] string Term = "",
    [property: JsonPropertyName("week")] int? Week = null,
    [property: JsonPropertyName("count")] int Count = 1,
    [property: JsonPropertyName("operation_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OperationId = null);
