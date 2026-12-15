using System.Text.Json.Serialization;

namespace Lingarr.Server.Models.Integrations.Translation;

public class GenerateResponse
{
    [JsonPropertyName("model")] 
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("response")] 
    public string Response { get; set; } = string.Empty;

    [JsonPropertyName("done")] 
    public bool Done { get; set; }
}

public class ChatResponse
{
    [JsonPropertyName("choices")] 
    public List<ChatChoice> Choices { get; set; } = new();

    [JsonPropertyName("usage")]
    public ChatUsage? Usage { get; set; }
}

public class ChatUsage
{
    [JsonPropertyName("prompt_tokens")]
    public int? PromptTokens { get; set; }

    [JsonPropertyName("completion_tokens")]
    public int? CompletionTokens { get; set; }

    [JsonPropertyName("total_tokens")]
    public int? TotalTokens { get; set; }

    [JsonPropertyName("prompt_tokens_details")]
    public ChatPromptTokensDetails? PromptTokensDetails { get; set; }
}

public class ChatPromptTokensDetails
{
    [JsonPropertyName("cached_tokens")]
    public int? CachedTokens { get; set; }
}

public class ChatChoice
{
    [JsonPropertyName("message")] 
    public ChatMessage Message { get; set; } = new();

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }
}

public class ChatMessage
{
    [JsonPropertyName("content")] 
    public string Content { get; set; } = string.Empty;
}