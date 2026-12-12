using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AwgEasy.Contracts;
using AwgEasy.Node;

namespace AwgEasy.Tests;

public sealed class NotifierAgentTests
{
    private const string Token = "1234567890abcdef1234567890abcdef";
    private const string Claim = "/api/v1/notifier/claim";

    [Fact]
    public async Task DisabledByDefaultAndRequiresSeparateCredential()
    {
        await using var disabled = new ControlPlaneFixture();
        using var anonymous = disabled.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.PostAsync(Claim, null)).StatusCode);

        await using var panel = new ControlPlaneFixture { NotifierToken = Token };
        using var admin = await panel.CreateAdminClientAsync();
        var status = await admin.GetFromJsonAsync<JsonElement>("/api/failover");
        Assert.Contains(status.GetProperty("notificationChannels").EnumerateArray(), item => item.GetString() == "awg-notifier");
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PostAsync(Claim, null)).StatusCode);
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token + "x");
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PostAsync(Claim, null)).StatusCode);
        using var agent = panel.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/v1/agents/any/desired")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/clients")).StatusCode);
    }

    [Fact]
    public async Task ExpiredLeaseCanBeClaimedAgainAndOldReceiptCannotRemoveIt()
    {
        var clock = new ManualClock();
        await using var panel = new ControlPlaneFixture { NotifierToken = Token, Clock = clock };
        using var admin = await panel.CreateAdminClientAsync();
        (await admin.PostAsync("/api/failover/test-notification", null)).EnsureSuccessStatusCode();
        using var agent = panel.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        async Task<NotificationJob> Take()
        {
            using var response = await agent.PostAsync(Claim, null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<NotificationJob>())!;
        }

        var first = await Take();
        Assert.Equal(HttpStatusCode.NoContent, (await agent.PostAsync(Claim, null)).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await Take();
        Assert.NotEqual(first.Receipt, second.Receipt);
        (await agent.PostAsync($"/api/v1/notifier/ack?receipt={first.Receipt}", null)).EnsureSuccessStatusCode();
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("Test notification", (await Take()).Title);
        clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(HttpStatusCode.NoContent, (await agent.PostAsync(Claim, null)).StatusCode);
    }

    [Fact]
    public async Task AgentRetriesRejectedTelegramMessageAndAcknowledgesSuccess()
    {
        var clock = new ManualClock();
        await using var panel = new ControlPlaneFixture { NotifierToken = Token, Clock = clock };
        using var admin = await panel.CreateAdminClientAsync();
        (await admin.PostAsync("/api/failover/test-notification", null)).EnsureSuccessStatusCode();
        var handler = new TelegramHandler(panel.Server.CreateHandler());
        using var http = new HttpClient(handler);
        var delivery = new NotificationDelivery(http,
            new NotifierSettings(new Uri("https://panel.test/api/v1/notifier/"), Token, "bot-secret", "-456"));

        await Assert.ThrowsAsync<InvalidDataException>(() => delivery.DeliverOneAsync(default));
        Assert.False(await delivery.DeliverOneAsync(default));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await delivery.DeliverOneAsync(default));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await delivery.DeliverOneAsync(default));
        Assert.Equal(2, handler.Attempts);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan interval) => _now += interval;
    }

    private sealed class TelegramHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Attempts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "panel.test")
            {
                return await base.SendAsync(request, cancellationToken);
            }

            Assert.Equal("https://api.telegram.org/botbot-secret/sendMessage", request.RequestUri.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Assert.Equal("-456", body.GetProperty("chat_id").GetString());
            Assert.StartsWith("Test notification\n\nSent from the panel by admin.", body.GetProperty("text").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = ++Attempts > 1 }) };
        }
    }
}
