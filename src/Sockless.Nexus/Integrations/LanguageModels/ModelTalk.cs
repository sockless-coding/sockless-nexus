using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.LanguageModels;

public sealed record ModelConnection(ModelApi Api, string Address, string Model, string? Key, string? Pin);

/// <summary>Unknown: the server doesn't say. Missing: it says that it has no such model.</summary>
public enum ModelState { Loaded, NotLoaded, Missing, Unknown }

/// <param name="IsLoaded">Null when the server doesn't say.</param>
public sealed record ServerModel(string Name, bool? IsLoaded);

/// <summary>Something that the model may look up.</summary>
/// <param name="Parameters">What it takes, as a JSON schema.</param>
public sealed record ModelTool(string Name, string Description, JsonObject Parameters);

/// <param name="Id">In the words of the server. Ollama gives none.</param>
public sealed record ModelCall(string Id, string Name, JsonElement Arguments);
public sealed record ModelAnswer(string Text, List<ModelCall> Calls);

/// <summary>
/// One conversation with a language model, over the API of OpenAI, Anthropic or Ollama. It knows nothing about devices, and what the
/// model says is only text.
/// </summary>
public sealed partial class ModelTalk : IDisposable
{
    /// <summary>A model on a computer at home can take minutes for a long text.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(4);

    /// <summary>Anthropic wants a limit. Thinking counts too.</summary>
    private const int MaxTokens = 8000;

    private readonly ModelConnection _connection;
    private readonly PinnedHttp _http;
    private readonly JsonArray _messages = [];
    private readonly JsonArray _tools = [];
    private readonly string _system;

    public ModelTalk(ModelConnection connection, string system = "", IEnumerable<ModelTool>? tools = null, TimeSpan? patience = null)
    {
        (_connection, _system, Model) = (connection, system, connection.Model);
        _http = new(connection.Address, connection.Pin, timeout: patience ?? Patience);
        if (connection.Api == ModelApi.Anthropic)
            _http.AddHeader("anthropic-version", "2023-06-01");
        if (connection.Key is { Length: > 0 } key)
            if (connection.Api == ModelApi.Anthropic)
                _http.AddHeader("x-api-key", key);
            else
                _http.AddHeader("Authorization", $"Bearer {key}");
        if (system != "" && connection.Api != ModelApi.Anthropic)
            _messages.Add(Message("system", system));
        foreach (var tool in tools ?? [])
            _tools.Add(connection.Api == ModelApi.Anthropic
                ? new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description, ["input_schema"] = tool.Parameters.DeepClone() }
                : new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description, ["parameters"] = tool.Parameters.DeepClone() } });
    }

    public void Dispose() => _http.Dispose();

    /// <summary>The name of the model. In the spelling of the server, once <see cref="StateAsync"/> found it there.</summary>
    public string Model { get; private set; }

    /// <summary>Whether the model can answer without being loaded first. Asking this loads nothing.</summary>
    public async Task<ModelState> StateAsync(CancellationToken ct)
    {
        var models = await ModelsAsync(ct);
        if (Find(models, _connection.Model) is { } model)
        {
            Model = model.Name;
            return model.IsLoaded switch { true => ModelState.Loaded, false => ModelState.NotLoaded, null => ModelState.Unknown };
        }
        // A service on the internet may know more names than it lists.
        return models.Exists(m => m.IsLoaded is not null) ? ModelState.Missing : ModelState.Unknown;
    }

    /// <summary>The models that the server has. Empty when it doesn't say. Asking this loads nothing.</summary>
    public async Task<List<ServerModel>> ModelsAsync(CancellationToken ct)
    {
        // LLM Router says what is loaded for all three APIs.
        if (await TryGetAsync("v1/models/capabilities", ct) is { } all && Items(all, "data") is { Count: > 0 } models && models.Exists(m => m.TryGetProperty("loaded", out _)))
            return [.. from m in models let name = Text(m, "id") where name is not null select new ServerModel(name, Get(m, "loaded").ValueKind == JsonValueKind.True)];
        if (_connection.Api != ModelApi.Ollama)
            return [.. Items(await TryGetAsync(_connection.Api == ModelApi.Anthropic ? "v1/models?limit=1000" : "v1/models", ct), "data").Select(m => Text(m, "id")).OfType<string>().Select(n => new ServerModel(n, null))];

        var names = Items(await TryGetAsync("api/tags", ct), "models").Select(m => Text(m, "name")).OfType<string>();
        var running = await TryGetAsync("api/ps", ct) is { } answer ? Items(answer, "models").Select(m => Text(m, "name")).OfType<string>().ToHashSet() : null;
        return [.. names.Union(running ?? []).Select(n => new ServerModel(n, running?.Contains(n)))];
    }

    /// <summary>
    /// The model that a person means. People don't always type capitals as the server has them, and servers can be strict about it. When
    /// that fits two, it is neither.
    /// </summary>
    public static ServerModel? Find(List<ServerModel> models, string name)
    {
        // Ollama adds the tag itself when nobody gave one.
        foreach (var wanted in new[] { name, name + ":latest" })
            if (models.Find(m => m.Name == wanted) is { } exact)
                return exact;
        foreach (var wanted in new[] { name, name + ":latest" })
            if (models.FindAll(m => m.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) is [var only])
                return only;
        return null;
    }

    public void Say(string text) => _messages.Add(Message("user", text));

    /// <summary>What a lookup found.</summary>
    public void Tell(ModelCall call, string result)
    {
        if (_connection.Api == ModelApi.Anthropic)
        {
            // All results of one answer have to be in one message.
            var block = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = call.Id, ["content"] = result };
            if (_messages[^1] is JsonObject last && (string?)last["role"] == "user" && last["content"] is JsonArray blocks)
                blocks.Add(block);
            else
                _messages.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(block) });
        }
        else
        {
            _messages.Add(_connection.Api == ModelApi.Ollama
                ? new JsonObject { ["role"] = "tool", ["tool_name"] = call.Name, ["content"] = result }
                : new JsonObject { ["role"] = "tool", ["tool_call_id"] = call.Id, ["content"] = result });
        }
    }

    /// <param name="mayLook">False makes it answer with what it knows by now.</param>
    /// <exception cref="SourceException">There is no usable answer.</exception>
    public async Task<ModelAnswer> AnswerAsync(CancellationToken ct, bool mayLook = true)
    {
        var body = new JsonObject { ["model"] = Model, ["messages"] = _messages.DeepClone() };
        if (_connection.Api == ModelApi.Anthropic)
        {
            body["max_tokens"] = MaxTokens;
            if (_system != "")
                body["system"] = _system;
        }
        else
        {
            body["stream"] = false;
        }
        if (_tools.Count > 0)
        {
            // Anthropic needs the list as long as the conversation has results in it.
            if (mayLook || _connection.Api == ModelApi.Anthropic)
                body["tools"] = _tools.DeepClone();
            if (!mayLook && _connection.Api == ModelApi.Anthropic)
                body["tool_choice"] = new JsonObject { ["type"] = "none" };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _connection.Api switch { ModelApi.Anthropic => "v1/messages", ModelApi.Ollama => "api/chat", _ => "v1/chat/completions" })
        {
            Content = JsonContent.Create(body),
        };
        var answer = await _http.SendAsync(request, ct);
        var (text, calls) = _connection.Api switch
        {
            ModelApi.Anthropic => ReadBlocks(answer),
            ModelApi.Ollama => ReadMessage(Get(answer, "message")),
            _ => ReadMessage(Items(answer, "choices") is [var first, ..] ? Get(first, "message") : default),
        };
        if (!mayLook)
            calls.Clear();
        if (text == "" && calls.Count == 0)
            throw new SourceException(Text(answer, "stop_reason") == "refusal" ? "The model declined to answer." : "The model gave an empty answer.");
        return new(text, calls);
    }

    private (string, List<ModelCall>) ReadMessage(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
            throw new SourceException("The answer isn't what this API gives. Is the right one chosen?");
        List<ModelCall> calls = [];
        foreach (var call in Items(message, "tool_calls"))
        {
            var function = Get(call, "function");
            if (Text(function, "name") is { } name)
                calls.Add(new(Text(call, "id") ?? "", name, Parse(Get(function, "arguments"))));
        }
        // Given back as it came. Only what the API knows: a server may add things of its own that it refuses to get back.
        var said = new JsonObject { ["role"] = "assistant", ["content"] = Text(message, "content") ?? "" };
        if (calls.Count > 0)
            said["tool_calls"] = JsonNode.Parse(Get(message, "tool_calls").GetRawText());
        _messages.Add(said);
        return (Clean(Text(message, "content") ?? ""), calls);
    }

    private (string, List<ModelCall>) ReadBlocks(JsonElement answer)
    {
        var blocks = Items(answer, "content");
        if (Get(answer, "content").ValueKind != JsonValueKind.Array)
            throw new SourceException("The answer isn't what this API gives. Is the right one chosen?");
        if (blocks.Count > 0) // also its thinking, which it wants back unchanged
            _messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = JsonNode.Parse(Get(answer, "content").GetRawText()) });
        return (Clean(string.Join("\n", blocks.Where(b => Text(b, "type") == "text").Select(b => Text(b, "text")))),
            [.. blocks.Where(b => Text(b, "type") == "tool_use").Select(b => new ModelCall(Text(b, "id") ?? "", Text(b, "name") ?? "", Parse(Get(b, "input"))))]);
    }

    /// <summary>OpenAI gives the arguments as text with JSON in it, and a model can get that wrong.</summary>
    private static JsonElement Parse(JsonElement arguments)
    {
        try
        {
            if (arguments.ValueKind == JsonValueKind.String)
                arguments = JsonSerializer.Deserialize<JsonElement>(arguments.GetString()!);
        }
        catch (JsonException)
        {
            arguments = default;
        }
        return arguments.ValueKind == JsonValueKind.Object ? arguments : JsonSerializer.SerializeToElement(new { });
    }

    /// <summary>A server that doesn't know this page, or doesn't want to tell, is no problem here. A wrong key is.</summary>
    private async Task<JsonElement?> TryGetAsync(string path, CancellationToken ct)
    {
        try
        {
            return await _http.GetAsync(path, ct);
        }
        catch (HttpStatusException e) when (e.Status != System.Net.HttpStatusCode.Unauthorized)
        {
            return null;
        }
    }

    private static JsonObject Message(string role, string text) => new() { ["role"] = role, ["content"] = text };
    private static JsonElement Get(JsonElement from, string name) => from.ValueKind == JsonValueKind.Object && from.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement from, string name) => Get(from, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static List<JsonElement> Items(JsonElement? from, string name) => from is { } element && Get(element, name) is { ValueKind: JsonValueKind.Array } list ? [.. list.EnumerateArray()] : [];

    /// <summary>Some servers leave the thinking in the text.</summary>
    private static string Clean(string text) => Thinking().Replace(text, "").Trim();

    [GeneratedRegex(@"^\s*<think>.*?</think>", RegexOptions.Singleline)]
    private static partial Regex Thinking();
}
