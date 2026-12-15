namespace Lingarr.Server.Interfaces.Services.Translation;

/// <summary>
/// Runs a raw chat completion for the translation harness without imposing the standard
/// batch translation prompt or response shape.
/// </summary>
public interface IChatCompletionService
{
    Task<string> CompleteAsync(
        string systemPrompt,
        string userPrompt,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken cancellationToken);
}
