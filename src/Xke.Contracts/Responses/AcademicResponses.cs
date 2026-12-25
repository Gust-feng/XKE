using System.Text.Json.Serialization;

namespace Xke.Contracts.Responses;

public sealed record ExamEntry(
    [property: JsonPropertyName("course")] string Course,
    [property: JsonPropertyName("time")] string Time,
    [property: JsonPropertyName("room")] string Room,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("campus")] string Campus,
    [property: JsonPropertyName("seat")] string Seat,
    [property: JsonPropertyName("week")] string Week,
    [property: JsonPropertyName("weekday")] string Weekday,
    [property: JsonPropertyName("periods")] string Periods);

public sealed record ScheduleAdjustment(
    [property: JsonPropertyName("course")] string Course,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("weeks")] string Weeks,
    [property: JsonPropertyName("before_time")] string BeforeTime,
    [property: JsonPropertyName("before_room")] string BeforeRoom,
    [property: JsonPropertyName("after_weeks")] string AfterWeeks,
    [property: JsonPropertyName("after_time")] string AfterTime,
    [property: JsonPropertyName("after_room")] string AfterRoom);

public sealed record GradeEntry(
    [property: JsonPropertyName("course")] string Course,
    [property: JsonPropertyName("score")] string Score,
    [property: JsonPropertyName("mark")] string Mark,
    [property: JsonPropertyName("credits")] string Credits,
    [property: JsonPropertyName("points")] string Points,
    [property: JsonPropertyName("category")] string Category);

public sealed record CreditProgress(
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("required")] decimal Required,
    [property: JsonPropertyName("earned")] decimal Earned);
