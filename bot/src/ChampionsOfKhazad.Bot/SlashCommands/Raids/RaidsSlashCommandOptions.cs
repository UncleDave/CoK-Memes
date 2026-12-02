using System.ComponentModel.DataAnnotations;

namespace ChampionsOfKhazad.Bot;

public record RaidsSlashCommandRaid(
    ulong ChannelId,
    DayOfWeek DayOfWeek,
    string Title,
    string TemplateId,
    string? DescriptionNote = null,
    string? ImageUrl = null
);

public class RaidsSlashCommandOptions
{
    public const string Key = "Raids";

    [Required]
    public required IEnumerable<RaidsSlashCommandRaid> Raids { get; init; }

    public IEnumerable<string> Mentions { get; init; } = [];
}
