using ChampionsOfKhazad.Bot.GenAi;
using ChampionsOfKhazad.Bot.Roster;
using Discord;
using MediatR;
using Microsoft.Extensions.Logging;

namespace ChampionsOfKhazad.Bot;

public class CharacterSlashCommand(
    ILogger<CharacterSlashCommand> logger,
    GuildRosterQueries? roster = null,
    ICharacterVerdictWriter? verdictWriter = null
) : INotificationHandler<CharacterSlashCommandExecuted>
{
    internal const string NameOption = "name";
    private const string ProfessionsUnavailable = "Not available.";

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
                embed = await CreateEmbedAsync(overview, character, cancellationToken);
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

    private async Task<Embed> CreateEmbedAsync(CharacterOverview overview, RosterCharacter character, CancellationToken cancellationToken)
    {
        var name = RosterText.Safe(character.FullName);
        if (name.Length > EmbedBuilder.MaxTitleLength)
            name = RosterText.Safe(Shorten(character.FullName, EmbedBuilder.MaxTitleLength / 2));
        var levelAndClass = $"Level {character.Level} {RosterText.Safe(character.ClassName)}";
        var description = $"**{levelAndClass}**";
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

        var embed = new EmbedBuilder().WithTitle(name).WithDescription(description).WithColor(ClassColour(character.ClassName));
        AddProfessionFields(embed, professions);
        if (overview.Talents is { } talents)
            embed.AddField("Talents", FormatTalents(talents));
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
        await AddVerdictAsync(embed, name, levelAndClass, cancellationToken);
        return embed.Build();
    }

    private async Task AddVerdictAsync(EmbedBuilder embed, string name, string levelAndClass, CancellationToken cancellationToken)
    {
        if (verdictWriter is null)
            return;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var sections = embed
                .Fields.Where(field => field.Value is not ProfessionsUnavailable)
                .ToDictionary(field => field.Name, field => field.Value.ToString()!);
            var card = new CharacterVerdictCard(name, levelAndClass, sections);
            var verdict = await verdictWriter.WriteAsync(card, Random.Shared.Next(2) == 0, deadline.Token).WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (verdict is not null)
                embed.AddField("Grub’s verdict", $"*{RosterText.Safe(verdict)}*");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogDebug("Character verdict unavailable: {FailureCategory}", exception.GetType().Name);
        }
    }

    private static void AddProfessionFields(EmbedBuilder embed, ProfessionObservation? professions)
    {
        if (professions?.Skills is not { Length: > 0 } skills)
        {
            embed.AddField("Professions", professions is { Complete: true } ? "No professions recorded." : ProfessionsUnavailable);
            return;
        }

        var sections = skills
            .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(skill => skill.Tier, StringComparer.Ordinal)
            .Select(FormatProfession)
            .GroupBy(row => row.Section, row => row.Text)
            .OrderBy(section => section.Key);
        foreach (var section in sections)
            embed.AddField($"{section.Key} professions", FormatFieldRows(section));
    }

    private static (ProfessionSection Section, string Text) FormatProfession(ProfessionSkill skill)
    {
        var (section, icon) = ProfessionDisplay(skill.Id);
        var rank =
            skill.Skill is not { } current ? "Unknown"
            : skill.MaxSkill is { } max ? $"{current}/{max}"
            : current.ToString();
        return (section, $"`{rank}` {icon} **{RosterText.ProfessionLabel(skill.Name, skill.Specialization)}**");
    }

    private static string FormatTalents(CharacterTalents talents)
    {
        var active = FormatBuild(talents.Active);
        return FormatFieldRows(talents.Alternate is { } alternate ? [$"**Active:** {active}", $"**Alternate:** {FormatBuild(alternate)}"] : [active]);

        static string FormatBuild(TalentTreePoints[] trees) =>
            trees.Length == 0 ? "No points recorded." : string.Join(" · ", trees.Select(tree => $"`{tree.Points}` {RosterText.Safe(tree.Name)}"));
    }

    private static string FormatFieldRows(IEnumerable<string> rows)
    {
        var text = string.Join('\n', rows);
        const int limit = EmbedFieldBuilder.MaxFieldValueLength;
        if (text.Length <= limit)
            return text;
        var lastBreak = text.LastIndexOf('\n', limit - 2);
        return lastBreak < 0 ? "…" : text[..lastBreak] + "\n…";
    }

    private static (ProfessionSection Section, string Icon) ProfessionDisplay(string id) =>
        id switch
        {
            "164" => (ProfessionSection.Primary, "🔨"),
            "165" => (ProfessionSection.Primary, "🥾"),
            "171" => (ProfessionSection.Primary, "🧪"),
            "182" => (ProfessionSection.Primary, "🌿"),
            "186" => (ProfessionSection.Primary, "⛏️"),
            "197" => (ProfessionSection.Primary, "🧵"),
            "202" => (ProfessionSection.Primary, "⚙️"),
            "333" => (ProfessionSection.Primary, "✨"),
            "393" => (ProfessionSection.Primary, "🐾"),
            "129" => (ProfessionSection.Secondary, "🩹"),
            "185" => (ProfessionSection.Secondary, "🍳"),
            "356" => (ProfessionSection.Secondary, "🎣"),
            _ => (ProfessionSection.Other, "🔹"),
        };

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
                "PRIEST" => 0xFEFEFEu,
                "ROGUE" => 0xFFF569u,
                "SHAMAN" => 0x0070DEu,
                "WARLOCK" => 0x9482C9u,
                "WARRIOR" => 0xC79C6Eu,
                _ => 0x64748Bu,
            }
        );

    private enum ProfessionSection
    {
        Primary,
        Secondary,
        Other,
    }
}
