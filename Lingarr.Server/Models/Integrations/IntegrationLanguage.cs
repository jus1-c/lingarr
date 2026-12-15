using System.Text.Json.Serialization;

namespace Lingarr.Server.Models.Integrations;

public class IntegrationLanguage
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}
