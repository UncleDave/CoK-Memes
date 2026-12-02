using System.Globalization;

namespace ChampionsOfKhazad.Bot.Tests;

public class RaidRequestTests
{
    [Theory]
    [InlineData("2026-12-02T12:00:00Z", "2026-12-09T18:30:00Z", "2026-12-10T18:30:00Z")]
    [InlineData("2026-12-08T12:00:00Z", "2026-12-09T18:30:00Z", "2026-12-10T18:30:00Z")]
    [InlineData("2026-07-07T12:00:00Z", "2026-07-08T17:30:00Z", "2026-07-09T17:30:00Z")]
    [InlineData("2026-07-07T22:15:00Z", "2026-07-15T17:30:00Z", "2026-07-16T17:30:00Z")]
    public void NextRaidWeekUsesCopenhagenDatesAndStartTimes(string now, string wednesdayUtc, string thursdayUtc)
    {
        var options = new RaidsSlashCommandOptions
        {
            Raids = [new(101, DayOfWeek.Wednesday, "Wednesday raid", "wowforever"), new(102, DayOfWeek.Thursday, "Thursday raid", "wowforever")],
        };

        var requests = RaidsSlashCommand.BuildRaidRequests(1, options, DateTimeOffset.Parse(now, CultureInfo.InvariantCulture)).ToArray();

        Assert.Equal([101UL, 102UL], requests.Select(raid => raid.ChannelId));
        Assert.Equal([UnixSeconds(wednesdayUtc), UnixSeconds(thursdayUtc)], requests.Select(raid => raid.Request.Date));
        Assert.All(requests, raid => Assert.Equal(raid.Request.Date, raid.Request.Time));
    }

    private static string UnixSeconds(string utc) =>
        DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
}
