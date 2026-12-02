using System.Globalization;
using ChampionsOfKhazad.Bot.RaidHelper;
using Discord;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ChampionsOfKhazad.Bot;

public class RaidsSlashCommand(
    IOptions<RaidsSlashCommandOptions> options,
    RaidHelperClient raidHelperClient,
    BotContext botContext,
    ILogger<RaidsSlashCommand> logger
) : INotificationHandler<RaidsSlashCommandExecuted>
{
    private const ushort RaidHelperDefaultSignupLimit = 9999;
    private static readonly TimeZoneInfo RaidTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");

    private static readonly string[] RaidNames =
    [
        "Prepare To Wipe Edition",
        "The Movie: The Game",
        "The Movie: The Game: The Sequel",
        "Leaf's Sandwich Edition",
        "Green Eggs And Spinach Edition",
        "Naked Snakes Edition",
        "7°C",
        "0 Wipes, 0 Liver",
        "Eeler Fault",
        "Keep Absti Up",
        "Money Shoe",
        "We Beavin'",
        "Punctual Cokebeard Edition",
        "Woop Woop!",
        "Cycloning!",
        "Rigd Edition",
        "Big Mac Edition",
        "Whopper Edition",
        "Chesand Edition",
        "Beans On Toast Edition",
        "The Guild Disbands Edition",
        "The Search For Ponty",
        "Texas Edition",
        "7 Drakes",
        "Mumquest",
        "Wooper vs Predator",
        "Frozen Coffee Edition",
        "Live From The Bath!",
        "Yoric Goes OOM Edition",
        "Free Gems Edition",
        "Rigd Edition",
        "Wooper's Cat Edition",
        "Rat Edition",
        "Camaraderie Edition",
        "Carbon Monoxide Edition",
        "DIG DIG DIG",
        "DANGER ZONE",
        "No fucking QUESTS",
        "Ample Bench Edition",
        "Live From Snurch!",
        "The Return of Huks",
        "The Return of Finky",
        "The Quest For The Magic Wrist",
        "PØLSE!",
        "Tariff Edition",
        "Shoes Off Edition",
        "Mage Needing All The Gear Edition",
        "Brought to you by Raid: Shadow Legends",
        "Brought to you by the letter 'R'",
        "Sponsored by NordVPN",
    ];

    private static readonly string[] RaidDescriptions =
    [
        "Bring your own glizzy.",
        "Yeet.",
        "If you haven't started pinging Cokebeard yet it's already too late.",
        "The one where Wooper finally gets pushed too far.",
        "Ask Beaver about his guns.",
        "Don't mass report Yoric again, it's not funny guys, come on.",
        "Don't mass report Endz again, it's not funny guys, come on... okay it was kinda funny.",
        "Jk, it's actually Naxx.",
        "The one where Sam and Mards finally kiss.",
        "Hey can we do some achievements?",
        "Stick around for the post-raid zeppelin show!",
        "Come, pig.",
        "BOOOOOOOOOOOOOONESTOOOOOOOOOOOOORM",
        "🎵 _If you want any loot trade Finky_ 🎵",
        "SUFFER, mortals, as your PATHETIC magic BETRAAAAYS YOU!",
        "GET OUT OF DEFILE GET OUT OF DEFILE GET OUT OF DEFILE GET OUT OF DEFILE",
        "So Wooper, how was your week?",
        "I've been kidnapped and forced to create amusing descriptions for raids! Please send help!",
        "If you or any of your loved ones have been affected by any of the issues raised in this raid, please call 0800-RAID-HELP.",
        "If you or any of your loved ones have been affected by the rat-like behaviour of certain rat-like individuals, please call 0800-RAT-HELP.",
        "I'm not a real raid description, I'm just a figment of your imagination.",
        "A minor and temporary distraction from digging.",
        "The one where we finally get to the bottom of the mystery of the missing glizzy.",
        "The one where everyone hits the correct target.",
        "The one where Sel sings us a song.",
        "The one where we all agree not to talk about the raid afterwards.",
        "The one where Viktor resets the boss.",
        "Unfortunately.",
    ];

    public async Task Handle(RaidsSlashCommandExecuted notification, CancellationToken cancellationToken)
    {
        var command = notification.Command;

        try
        {
            var clearChannelTasks = options.Value.Raids.Select(x => ClearChannelAsync(x.ChannelId));
            await Task.WhenAll(clearChannelTasks);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error clearing channels for new raids");
        }

        var createRaidTasks = BuildRaidRequests(command.User.Id, options.Value, DateTimeOffset.UtcNow)
            .Select(raid => raidHelperClient.CreateEventAsync(botContext.Guild.Id, raid.ChannelId, raid.Request));

        await Task.WhenAll(createRaidTasks);
    }

    private async Task ClearChannelAsync(ulong channelId)
    {
        var channel = await botContext.Guild.GetChannelAsync(channelId);

        if (channel is not ITextChannel textChannel)
            throw new ApplicationException("Channel was not found or is not a text channel");

        var messages = await textChannel.GetMessagesAsync().FlattenAsync();
        var deletionTasks = messages.Select(x => x.DeleteAsync());

        await Task.WhenAll(deletionTasks);
    }

    internal static IEnumerable<(ulong ChannelId, CreateEventRequest Request)> BuildRaidRequests(
        ulong userId,
        RaidsSlashCommandOptions options,
        DateTimeOffset now
    )
    {
        const DayOfWeek resetDay = DayOfWeek.Wednesday;
        var today = TimeZoneInfo.ConvertTime(now, RaidTimeZone).Date;
        var firstRaidDayOfWeek = options.Raids.Min(x => x.DayOfWeek.Offset(resetDay));
        var dayOfWeek = today.DayOfWeek.Offset(resetDay);
        var dateOffset = dayOfWeek >= firstRaidDayOfWeek ? 7 - (int)dayOfWeek : 0;

        foreach (var raid in options.Raids)
        {
            var localStart = today.NextDayOfWeek(raid.DayOfWeek, dateOffset).Add(new TimeSpan(19, 30, 0));
            var utcStart = TimeZoneInfo.ConvertTimeToUtc(localStart, RaidTimeZone);
            var timestamp = new DateTimeOffset(utcStart).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var description = RandomUtils.PickRandom(RaidDescriptions);
            if (!string.IsNullOrWhiteSpace(raid.DescriptionNote))
                description += $"\n\n{raid.DescriptionNote}";

            yield return (
                raid.ChannelId,
                new CreateEventRequest
                {
                    LeaderId = userId.ToString(),
                    TemplateId = raid.TemplateId,
                    Date = timestamp,
                    Time = timestamp,
                    Title = $"{raid.Title}: {RandomUtils.PickRandom(RaidNames)}",
                    Description = description,
                    AdvancedSettings = new CreateEventRequestAdvancedSettings
                    {
                        Duration = 210,
                        Limit = RaidHelperDefaultSignupLimit,
                        LockAtLimit = false,
                        BenchOverflow = false,
                        QueueBench = false,
                        Image = raid.ImageUrl,
                        FontStyle = 0,
                        TentativeEmote = "remove",
                        Mentions = string.Join(',', options.Mentions),
                    },
                }
            );
        }
    }
}
