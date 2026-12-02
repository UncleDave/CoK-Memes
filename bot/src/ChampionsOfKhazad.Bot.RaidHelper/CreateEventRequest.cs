using System.Text.Json.Serialization;

namespace ChampionsOfKhazad.Bot.RaidHelper;

public class CreateEventRequestAdvancedSettings
{
    public ushort? Duration { get; set; }
    public ushort? Limit { get; set; }

    [JsonPropertyName("lock_at_limit")]
    public bool? LockAtLimit { get; set; }

    [JsonPropertyName("bench_overflow")]
    public bool? BenchOverflow { get; set; }

    [JsonPropertyName("queue_bench")]
    public bool? QueueBench { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Image { get; set; }

    [JsonPropertyName("font_style")]
    public ushort? FontStyle { get; set; }

    [JsonPropertyName("tentative_emote")]
    public string? TentativeEmote { get; set; }

    public string? Mentions { get; set; }
}

public class CreateEventRequest
{
    public required string LeaderId { get; init; }
    public string? TemplateId { get; set; }
    public string? Date { get; set; }
    public string? Time { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public CreateEventRequestAdvancedSettings? AdvancedSettings { get; set; }
}
