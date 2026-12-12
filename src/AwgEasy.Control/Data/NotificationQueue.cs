using AwgEasy.Contracts;

namespace AwgEasy.Control;

// Local to the originating panel, like events. An interrupted delivery becomes claimable
// again without a background reaper, including after a panel restart.
public sealed class NotificationQueue(Database database, TimeProvider clock) : INotificationChannel
{
    public string Name => "awg-notifier";

    public Task SendAsync(Notification notification, CancellationToken cancellationToken)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM notification_queue WHERE created <= $cutoff;
            INSERT INTO notification_queue (title, message, created, available)
            VALUES ($title, $message, $now, $now);
            """;
        var now = clock.GetUtcNow();
        command.Parameters.AddWithValue("$cutoff", now.AddDays(-7).ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$title", notification.Title);
        command.Parameters.AddWithValue("$message", notification.Message);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public NotificationJob? Claim()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        // Selection and lease are one SQLite write even with several competing pollers.
        command.CommandText = """
            UPDATE notification_queue SET receipt = $receipt, available = $until
            WHERE id = (SELECT id FROM notification_queue
                        WHERE available <= $now AND created > $cutoff ORDER BY available, id LIMIT 1)
            RETURNING title, message;
            """;
        var now = clock.GetUtcNow();
        var receipt = Guid.NewGuid();
        command.Parameters.AddWithValue("$receipt", receipt);
        command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$until", now.AddMinutes(1).ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$cutoff", now.AddDays(-7).ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        return reader.Read() ? new NotificationJob(receipt, reader.GetString(0), reader.GetString(1)) : null;
    }

    public void Acknowledge(Guid receipt)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM notification_queue WHERE receipt = $receipt";
        command.Parameters.AddWithValue("$receipt", receipt);
        command.ExecuteNonQuery();
    }
}
