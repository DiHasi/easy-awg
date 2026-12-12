using System.Security.Cryptography;
using System.Text;
using AwgEasy.Contracts;

namespace AwgEasy.Control;

public static class NotifierApi
{
    public static void MapNotifierApi(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/notifier");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var token = http.RequestServices.GetRequiredService<ControlOptions>().Notifications.NotifierToken;
            if (string.IsNullOrEmpty(token))
            {
                return TypedResults.NotFound();
            }

            var supplied = http.Request.Headers.Authorization.ToString();
            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes($"Bearer {token}")))
            {
                return TypedResults.Unauthorized();
            }

            http.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        group.MapPost("/claim", IResult (NotificationQueue queue) =>
            queue.Claim() is { } job
                ? TypedResults.Json(job, ContractsJsonContext.Default.NotificationJob)
                : TypedResults.NoContent());

        group.MapPost("/ack", (NotificationQueue queue, Guid receipt) =>
        {
            queue.Acknowledge(receipt);
            return TypedResults.NoContent();
        });
    }
}
