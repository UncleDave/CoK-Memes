using System.Net.Http.Json;

namespace ChampionsOfKhazad.Bot.RaidHelper;

public class RaidHelperClient(HttpClient httpClient)
{
    public async Task<EventsResponse> GetEventsAsync(ulong guildId)
    {
        var response = await httpClient.GetFromJsonAsync<EventsResponse>($"v4/servers/{guildId}/events");

        return response ?? throw new ApplicationException("Failed to get events");
    }

    public async Task CreateEventAsync(ulong guildId, ulong channelId, CreateEventRequest request)
    {
        using var response = await httpClient.PostAsJsonAsync($"v4/servers/{guildId}/channels/{channelId}/event", request);
        response.EnsureSuccessStatusCode();
    }
}
