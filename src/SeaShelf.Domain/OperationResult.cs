namespace SeaShelf.Domain;

public enum OperationStatus
{
    Success,
    Offline,
    NotConfigured,
    NotFound,
    Failed
}

public sealed record OperationResult<T>(OperationStatus Status, T? Value, string? Error = null)
{
    public bool IsSuccess => Status == OperationStatus.Success;
}
