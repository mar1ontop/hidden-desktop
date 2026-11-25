namespace Nf10.Core.Bridge;


public sealed class BridgeErrorException : InvalidOperationException
{
    public BridgeErrorException(string message, string? errorCode = null)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public string? ErrorCode { get; }
}
