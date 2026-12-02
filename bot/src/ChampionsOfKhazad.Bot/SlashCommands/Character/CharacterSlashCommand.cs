using ChampionsOfKhazad.Bot.Roster;
using Discord;
using MediatR;
using Microsoft.Extensions.Logging;

namespace ChampionsOfKhazad.Bot;

public class CharacterSlashCommand(ILogger<CharacterSlashCommand> logger, GuildRosterQueries? roster = null)
    : INotificationHandler<CharacterSlashCommandExecuted>
{
    internal const string NameOption = "name";

    public Task Handle(CharacterSlashCommandExecuted notification, CancellationToken cancellationToken) =>
        HandleAsync(notification.Command, cancellationToken);

    internal async Task HandleAsync(ISlashCommandInteraction command, CancellationToken cancellationToken)
    {
        string? text = null;
        Embed? embed = null;
        try
        {
            var name = command.Data.Options.FirstOrDefault(option => option.Name == NameOption)?.Value as string;
            var overview =
                roster is not null && command.GuildId is { } guildId
                    ? await roster.GetCharacterOverviewAsync(guildId, name, cancellationToken)
                    : new CharacterOverview { Status = "unavailable" };
            if (overview.Character is { } character)
                embed = CreateEmbed(overview, character);
            else
                text = overview.Status switch
                {
                    "invalid_query" => "Enter a character name or choose one from the suggestions.",
                    "no_data" => "No guild roster has been collected yet.",
                    "refresh_failed" => "The roster refresh failed; no collected roster is available yet.",
                    "empty" => "The collected guild roster is empty.",
                    "no_match" => "No current guild character matches that name.",
                    "ambiguous_name" => "More than one character matches. Choose a character from the suggestions or enter the full name.",
                    _ => "Character sheets are not available here.",
                };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Character lookup failed");
            text = "The character lookup failed. Try again later.";
        }

        await command.FollowupAsync(text, embed: embed, allowedMentions: AllowedMentions.None, options: new() { CancelToken = cancellationToken });
    }

    internal static async Task<AutocompleteResult[]> CompleteNameAsync(
        GuildRosterQueries roster,
        ulong guildId,
        string? input,
        CancellationToken cancellationToken
    )
    {
        const int maxChoiceLength = 100;
        var characters = await roster.SuggestCharactersAsync(guildId, input, 25, cancellationToken);
        var duplicateNames = characters
            .GroupBy(character => character.FullName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return characters
            .Where(character => character.Key.Length < maxChoiceLength)
            .Select(
                (character, index) =>
                {
                    var suffix = duplicateNames.Contains(character.FullName) ? $" · {index + 1}" : "";
                    return new AutocompleteResult(
                        Shorten(character.FullName, maxChoiceLength - suffix.Length) + suffix,
                        $"{GuildRosterQueries.CharacterSelectionPrefix}{character.Key}"
                    );
                }
            )
            .ToArray();
    }

    private static Embed CreateEmbed(CharacterOverview overview, RosterCharacter character)
    {
        var name = RosterText.Safe(character.FullName);
        if (name.Length > EmbedBuilder.MaxTitleLength)
            name = RosterText.Safe(Shorten(character.FullName, EmbedBuilder.MaxTitleLength / 2));
        var description = $"**Level {character.Level} {RosterText.Safe(character.ClassName)}**\n{RosterText.Safe(overview.GuildName)}";
        var professions = character.Professions;
        var hasProfessionData = professions is { Complete: true } || professions?.Skills.Length > 0;
        var warning = (overview.LastRefreshFailed, hasProfessionData && character.ProfessionRefreshFailed) switch
        {
            (true, true) => "Roster and profession checks failed. Showing retained data.",
            (true, false) => "The roster check failed. Showing retained data.",
            (false, true) => "The profession check failed. Showing retained data.",
            _ => null,
        };
        if (warning is not null)
            description += $"\n\n*{warning}*";

        var embed = new EmbedBuilder()
            .WithTitle(name)
            .WithDescription(description)
            .WithColor(ClassColour(character.ClassName))
            .AddField("Professions", FormatProfessions(professions));
        if (overview.PortraitUrl is { } portrait)
            embed.WithThumbnailUrl(portrait.AbsoluteUri);
        if (overview.IsMock)
            embed.WithAuthor("Mock roster");
        var checkedAt = overview.CheckedAtUtc;
        if (hasProfessionData)
            checkedAt = (checkedAt, character.ProfessionsCheckedAtUtc) switch
            {
                ({ } rosterCheck, { } professionCheck) => rosterCheck <= professionCheck ? rosterCheck : professionCheck,
                _ => null,
            };
        if (checkedAt is { } timestamp)
            embed.WithFooter("Last checked").WithTimestamp(new DateTimeOffset(timestamp, TimeSpan.Zero));
        return embed.Build();
    }

    private static string FormatProfessions(ProfessionObservation? professions)
    {
        if (professions is null || professions.Skills.Length == 0)
            return professions is { Complete: true } ? "No professions recorded." : "Not available.";
        var text = string.Join(
            '\n',
            professions
                .Skills.OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(skill => skill.Tier, StringComparer.Ordinal)
                .Select(skill =>
                {
                    var rank =
                        skill.Skill is not { } current ? "Rank unknown"
                        : skill.MaxSkill is { } max ? $"{current}/{max}"
                        : current.ToString();
                    return $"**{RosterText.ProfessionLabel(skill.Name, skill.Specialization)}** · {rank}";
                })
        );
        const int limit = EmbedFieldBuilder.MaxFieldValueLength;
        return text.Length <= limit ? text : text[..text.LastIndexOf('\n', limit - 2)] + "\n…";
    }

    private static string Shorten(string value, int limit) =>
        value.Length <= limit ? value : value[..(char.IsHighSurrogate(value[limit - 2]) ? limit - 2 : limit - 1)] + "…";

    private static Color ClassColour(string name) =>
        new(
            name.ToUpperInvariant() switch
            {
                "DRUID" => 0xFF7D0Au,
                "HUNTER" => 0xABD473u,
                "MAGE" => 0x69CCF0u,
                "PALADIN" => 0xF58CBAu,
                "PRIEST" => 0xFFFFFFu,
                "ROGUE" => 0xFFF569u,
                "SHAMAN" => 0x0070DEu,
                "WARLOCK" => 0x9482C9u,
                "WARRIOR" => 0xC79C6Eu,
                _ => 0x64748Bu,
            }
        );
}
