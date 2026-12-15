using Lingarr.Contracts.Exceptions;

namespace Lingarr.Server.Exceptions;

/// <summary>
/// Raised when the provider rejects a harness request because the input exceeds the model context.
/// </summary>
public class TranslationContextException : TranslationException
{
    public TranslationContextException(string message, Exception? exception = null)
        : base(message, exception)
    {
    }
}

/// <summary>
/// Raised when the provider stops a harness response because it reached the output token limit.
/// </summary>
public class TranslationOutputTruncatedException : TranslationException
{
    public TranslationOutputTruncatedException(string message, Exception? exception = null)
        : base(message, exception)
    {
    }
}
