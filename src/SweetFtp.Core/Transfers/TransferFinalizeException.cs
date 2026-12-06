namespace SweetFtp.Core.Transfers;

/// <summary>
/// All data was sent, but the server did not confirm the end of the transfer (or the confirmation failed).
/// The queue then checks the file on a fresh connection.
/// </summary>
public sealed class TransferFinalizeException : IOException
{
    public TransferFinalizeException(string message)
        : base(message)
    {
    }

    public TransferFinalizeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
