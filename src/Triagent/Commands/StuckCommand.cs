using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Triagent.Config;
using Triagent.Data;
using Triagent.Models;

namespace Triagent.Commands;

public static class StuckCommand
{
    public static async Task<int> RunAsync(string? repo, bool json, TriagentConfig config, CancellationToken ct)
    {
        await using var db = await IssueDb.OpenAsync(config.ResolvedDbPath, ct);
        var output = Render(await db.QueryStuckAsync(repo, ct), json);
        if (output.Length > 0) Console.WriteLine(output);
        return 0;
    }

    internal static string Render(IReadOnlyList<StuckIssue> stuck, bool json)
    {
        if (json) return JsonSerializer.Serialize(stuck, StuckJsonContext.Default.IReadOnlyListStuckIssue);

        var text = new StringBuilder();
        foreach (var (issue, attempt) in stuck)
        {
            if (text.Length > 0) text.AppendLine();
            text.AppendLine($"#{issue.Number}  {attempt.GaveUp!.Value.ToDisplay()}  {issue.Title}");
            text.AppendLine($"  {attempt.Reason}");
            foreach (var question in attempt.Questions) text.AppendLine($"  ? {question}");
        }
        return text.ToString().TrimEnd();
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IReadOnlyList<StuckIssue>))]
internal partial class StuckJsonContext : JsonSerializerContext;
