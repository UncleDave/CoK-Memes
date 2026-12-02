using System.Text.Json;
using ChampionsOfKhazad.Bot.RaidHelper;
using Microsoft.Extensions.Configuration;

namespace ChampionsOfKhazad.Bot.Tests;

public class RaidConfigurationTests
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void WednesdayAndThursdayUseDistinctRaidSignups(string environment)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Path.Combine(AppContext.BaseDirectory, "BotConfiguration"))
            .AddJsonFile("appsettings.json")
            .AddJsonFile($"appsettings.{environment}.json")
            .Build();
        var options = configuration.GetSlashCommandSection(RaidsSlashCommandOptions.Key).Get<RaidsSlashCommandOptions>()!;
        var raids = options.Raids.ToArray();

        Assert.Equal([DayOfWeek.Wednesday, DayOfWeek.Thursday], raids.Select(raid => raid.DayOfWeek));
        Assert.All(raids, raid => Assert.NotEqual(0UL, raid.ChannelId));
        Assert.NotEqual(raids[0].ChannelId, raids[1].ChannelId);

        var requests = RaidsSlashCommand.BuildRaidRequests(1, options, new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
        Assert.Collection(
            requests,
            wednesday =>
            {
                Assert.Equal(raids[0].ChannelId, wednesday.ChannelId);
                Assert.Matches(@"^The Barrow Deeps \(10m\): \S", Assert.IsType<string>(wednesday.Request.Title));
                var description = Assert.IsType<string>(wednesday.Request.Description);
                Assert.False(string.IsNullOrWhiteSpace(description));
                Assert.DoesNotContain("Onyxia", description, StringComparison.OrdinalIgnoreCase);
                AssertOpenForeverSignup(wednesday.Request, "GDL98CW02PR11792099110823.png");
            },
            thursday =>
            {
                Assert.Equal(raids[1].ChannelId, thursday.ChannelId);
                Assert.Matches(@"^Hyjal Summit \(20m\): \S", Assert.IsType<string>(thursday.Request.Title));
                const string onyxiaNote = "\n\nOnyxia afterward _if_ we have time.";
                var description = Assert.IsType<string>(thursday.Request.Description);
                Assert.EndsWith(onyxiaNote, description);
                Assert.False(string.IsNullOrWhiteSpace(description[..^onyxiaNote.Length]));
                AssertOpenForeverSignup(thursday.Request, "DLD9HJ9TBB2B1792099111008.png");
            }
        );
    }

    private static void AssertOpenForeverSignup(CreateEventRequest request, string expectedImageFile)
    {
        var payload = JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web);
        Assert.Equal("wowforever", payload.GetProperty("templateId").GetString());

        var settings = payload.GetProperty("advancedSettings");
        Assert.Equal(9999, settings.GetProperty("limit").GetInt32());
        Assert.False(settings.GetProperty("lock_at_limit").GetBoolean());
        Assert.False(settings.GetProperty("bench_overflow").GetBoolean());
        Assert.False(settings.GetProperty("queue_bench").GetBoolean());
        Assert.Equal($"https://bnetcmsus-a.akamaihd.net/cms/content_entry_media/{expectedImageFile}", settings.GetProperty("image").GetString());
    }
}
