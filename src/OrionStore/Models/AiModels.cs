namespace OrionStore.Models;

public enum AiProvider
{
    Gemini,
    OpenAI,
    Claude,
    OpenRouter,
    Groq,
    DeepSeek,
    Mistral,
    Custom
}

public sealed class AiChatMessage
{
    public string Role { get; init; } = "user"; // "user" or "assistant"
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class AiSettings
{
    public bool Enabled { get; set; }
    public bool ConsentAccepted { get; set; }
    public AiProvider? ConsentedProvider { get; set; }
    public AiProvider SelectedProvider { get; set; } = AiProvider.Gemini;
    public string Model { get; set; } = string.Empty;
    public string CustomEndpointUrl { get; set; } = string.Empty;
}
