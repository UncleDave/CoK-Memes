using System.Net;
using ChampionsOfKhazad.Bot.RaidHelper;

namespace ChampionsOfKhazad.Bot.Tests;

public class RaidHelperClientTests
{
    [Fact]
    public async Task CreateEventReportsRejectedRequests()
    {
        using var httpClient = new HttpClient(new RejectingHandler()) { BaseAddress = new Uri("https://raid-helper.test/api/") };
        var client = new RaidHelperClient(httpClient);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CreateEventAsync(1, 2, new CreateEventRequest { LeaderId = "3" })
        );

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    private sealed class RejectingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
    }
}
