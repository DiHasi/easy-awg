namespace AwgEasy.Contracts;

// Each claim gets a fresh receipt, so a late acknowledgement cannot delete a new claim.
public sealed record NotificationJob(Guid Receipt, string Title, string Message);
