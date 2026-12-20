namespace FopherSync.Core.Security;

/// <summary>
/// Thrown when Windows DPAPI encryption fails. Callers must fail closed:
/// never fall back to persisting a secret in plain text.
/// </summary>
public class SecretProtectionException : Exception
{
    public SecretProtectionException(string message) : base(message) { }
    public SecretProtectionException(string message, Exception innerException) : base(message, innerException) { }
}