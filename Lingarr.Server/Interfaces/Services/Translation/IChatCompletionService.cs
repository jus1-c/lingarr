using Lingarr.Server.Models.RequestTemplates;

namespace Lingarr.Server.Interfaces.Services.Translation;

/// <summary>
/// Runs one chat completion over a shared conversation history for the translation harness.
/// </summary>
public interface IChatCompletionService
{
    Task<string> CompleteConversationAsync(
        IReadOnlyList<ChatMessage> messages,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken cancellationToken);
}
