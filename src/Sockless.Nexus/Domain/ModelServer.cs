namespace Sockless.Nexus.Domain;

/// <summary>Which API a server for language models speaks. Many others speak one of these too. Stored by name.</summary>
public enum ModelApi { Off, OpenAi, Anthropic, Ollama }

/// <summary>The language model that may explain things. Nothing in Nexus depends on it. There is at most one row.</summary>
public sealed class ModelServer
{
    public const int OnlyId = 1;

    public int Id { get; init; } = OnlyId;
    public ModelApi Api { get; set; }

    /// <summary>Ends with a slash. HTTP only when an Admin chose that.</summary>
    public string Address { get; set; } = "";
    public string Model { get; set; } = "";

    /// <summary>Encrypted. Empty for a server that needs none.</summary>
    public string ProtectedKey { get; set; } = "";

    /// <summary>The certificate that an Admin accepted.</summary>
    public string? Pin { get; set; }

    /// <summary>Also ask when the server doesn't say whether the model is loaded. It may then load it, and unload another.</summary>
    public bool AskWhenUnknown { get; set; }

    public object Snapshot() => new { Api = Api.ToString(), Address, Model, HasKey = ProtectedKey != "", Pin, AskWhenUnknown };
}
