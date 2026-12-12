using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using AwgEasy.Contracts;

namespace AwgEasy.Node;

public sealed record NotifierSettings(Uri Panel, string Token, string BotToken, string ChatId)
{
    public static NotifierSettings FromEnvironment(NodeOptions options)
    {
        static string Required(string key) =>
            Environment.GetEnvironmentVariable(key)?.Trim() is { Length: > 0 } value
                ? value : throw new InvalidOperationException($"{key} is required for AWG_ROLE=notifier.");

        if (!Uri.TryCreate(options.ControlUrl, UriKind.Absolute, out var panel)
            || panel.Scheme != Uri.UriSchemeHttps || panel.UserInfo.Length != 0
            || panel.Query.Length != 0 || panel.Fragment.Length != 0)
        {
            throw new InvalidOperationException("AWG_CONTROL_URL must be an HTTPS panel URL.");
        }

        var token = Required("AWG_NOTIFIER_TOKEN");
        if (token.Length < 32)
        {
            throw new InvalidOperationException("AWG_NOTIFIER_TOKEN must contain at least 32 characters.");
        }

        return new(new Uri(panel.AbsoluteUri.TrimEnd('/') + "/api/v1/notifier/"), token,
            Required("AWG_NOTIFY_TELEGRAM_BOT_TOKEN"), Required("AWG_NOTIFY_TELEGRAM_CHAT_ID"));
    }
}

internal sealed record NotifierMessage(
    [property: JsonPropertyName("chat_id")] string ChatId,
    string Text,
    [property: JsonPropertyName("disable_web_page_preview")] bool DisableWebPagePreview = true);

internal sealed record TelegramResult(bool Ok);

public sealed class NotificationDelivery(HttpClient http, NotifierSettings settings)
{
    public async Task<bool> DeliverOneAsync(CancellationToken cancellationToken)
    {
        using var response = await PostPanelAsync("claim", cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return false;
        }

        var job = await response.Content.ReadFromJsonAsync(ContractsJsonContext.Default.NotificationJob, cancellationToken)
            ?? throw new InvalidDataException("Missing notification.");
        var text = $"{job.Title}\n\n{job.Message}";
        if (text.Length > 4096)
        {
            var end = char.IsHighSurrogate(text[4094]) ? 4094 : 4095;
            text = text[..end] + "…";
        }

        using var sent = await http.PostAsJsonAsync(
            $"https://api.telegram.org/bot{settings.BotToken}/sendMessage",
            new NotifierMessage(settings.ChatId, text), NodeJsonContext.Default.NotifierMessage, cancellationToken);
        sent.EnsureSuccessStatusCode();
        if (await sent.Content.ReadFromJsonAsync(NodeJsonContext.Default.TelegramResult, cancellationToken) is not { Ok: true })
        {
            throw new InvalidDataException("Telegram refused delivery.");
        }

        using var ack = await PostPanelAsync($"ack?receipt={job.Receipt:D}", cancellationToken);
        ack.EnsureSuccessStatusCode();
        return true;
    }

    private async Task<HttpResponseMessage> PostPanelAsync(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.Panel, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
        return await http.SendAsync(request, cancellationToken);
    }
}

public sealed class NotifierLoop(NotificationDelivery delivery, NodeOptions options, ILogger<NotifierLoop> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("awg-notifier polling for Telegram notifications");
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = options.PollInterval;
            try
            {
                if (await delivery.DeliverOneAsync(stoppingToken))
                {
                    logger.LogInformation("Telegram notification acknowledged");
                    delay = TimeSpan.FromSeconds(1);
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                // Neither the Telegram request URL nor the message belongs in logs.
                logger.LogWarning("Notification delivery failed ({Type}, HTTP {Status})",
                    error.GetType().Name, (error as HttpRequestException)?.StatusCode);
            }
            await Task.Delay(delay, stoppingToken);
        }
    }
}
