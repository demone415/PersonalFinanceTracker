namespace FinanceTracker.Domain.Entities;

/// <summary>A reservation and, once completed, the response to an idempotent request.</summary>
public class IdempotencyRecord
{
    public Guid Id { get; private set; }
    public string Key { get; private set; } = null!;
    public Guid UserId { get; private set; }
    public string RequestMethod { get; private set; } = null!;
    public string RequestPath { get; private set; } = null!;
    public string RequestFingerprint { get; private set; } = null!;
    public int StatusCode { get; private set; }
    public string ResponseBody { get; private set; } = string.Empty;
    public string? ResponseLocation { get; private set; }
    public bool Completed { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }

    private IdempotencyRecord() { }

    public IdempotencyRecord(string key, Guid userId, string requestMethod, string requestPath, string requestFingerprint)
    {
        Id = Guid.CreateVersion7();
        Key = key;
        UserId = userId;
        RequestMethod = requestMethod;
        RequestPath = requestPath;
        RequestFingerprint = requestFingerprint;
        CreatedAt = DateTimeOffset.UtcNow;
        ExpiresAt = CreatedAt.AddHours(24);
    }

    public void Complete(int statusCode, string responseBody, string? location)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
        ResponseLocation = location;
        Completed = true;
    }
}
