namespace FinanceTracker.Application.Features.Import;

public sealed record ImportDispatchPayload(string SourceObjectKey, Guid ProjectId);
