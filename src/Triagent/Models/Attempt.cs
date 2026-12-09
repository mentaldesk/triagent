using System.Text.Json.Serialization;

namespace Triagent.Models;

[JsonConverter(typeof(JsonStringEnumConverter<GiveUpCategory>))]
public enum GiveUpCategory
{
    [JsonStringEnumMemberName("decide")] Decide,
    [JsonStringEnumMemberName("not-yet")] NotYet,
    [JsonStringEnumMemberName("close")] Close,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("other")] Other,
}

public static class GiveUpCategories
{
    public const string Choices = "decide | not-yet | close | failed | other";

    public static string ToDbValue(this GiveUpCategory category) => category switch
    {
        GiveUpCategory.Decide => "decide",
        GiveUpCategory.NotYet => "not-yet",
        GiveUpCategory.Close => "close",
        GiveUpCategory.Failed => "failed",
        GiveUpCategory.Other => "other",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown give-up category."),
    };

    public static GiveUpCategory? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "decide" => GiveUpCategory.Decide,
        "not-yet" => GiveUpCategory.NotYet,
        "close" => GiveUpCategory.Close,
        "failed" => GiveUpCategory.Failed,
        "other" => GiveUpCategory.Other,
        _ => null,
    };

    public static string ToDisplay(this GiveUpCategory category) => category switch
    {
        GiveUpCategory.Decide => "Decide",
        GiveUpCategory.NotYet => "Not yet",
        GiveUpCategory.Close => "Close?",
        GiveUpCategory.Failed => "Failed",
        _ => "Other",
    };
}

// One agent run at an issue: started when the run claims it, ended with a PR or a give-up, released by a retry.
public sealed record Attempt
{
    public long Id { get; init; }
    public required string Repo { get; init; }
    public required int Number { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public string? Branch { get; init; }
    public string? SessionId { get; init; }
    public string? CliSessionId { get; init; }
    public string? PrUrl { get; init; }
    public GiveUpCategory? GaveUp { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<string> Questions { get; init; } = [];
    public DateTimeOffset? ReleasedAt { get; init; }

    [JsonIgnore]
    public bool IsStuck => GaveUp is not null && ReleasedAt is null;
}

public sealed record AttemptEnd(
    string? PrUrl,
    GiveUpCategory? GaveUp,
    string? Reason,
    IReadOnlyList<string> Questions,
    string? Branch = null,
    string? SessionId = null,
    string? CliSessionId = null);

public sealed record IssueNote(long Id, string Repo, int Number, DateTimeOffset CreatedAt, string Text);

public sealed record StuckIssue(IssueRow Issue, Attempt Attempt);
