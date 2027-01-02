using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sockless.Nexus.Fakes;

/// <summary>A server for language models, with the APIs of OpenAI, Anthropic and Ollama. It doesn't think: it says what it was told to say.</summary>
public sealed class FakeModel : FakeHttps
{
    public const string Key = "made-up-model-key", Name = "small-one";

    public bool IsEncrypted { get; init; } = true;
    protected override bool HasCertificate => IsEncrypted;

    public bool IsLoaded { get; set; } = true;

    /// <summary>As LLM Router does. Others don't say what is loaded, except for Ollama.</summary>
    public bool SaysWhatIsLoaded { get; set; } = true;
    public string Answer { get; set; } = "This is made up: nothing stands out.";
    public TimeSpan Takes { get; set; }

    /// <summary>An answer that is no answer, such as a web page.</summary>
    public bool TalksNonsense { get; set; }

    /// <summary>What it looks up before it answers, one in each turn.</summary>
    public ConcurrentQueue<(string Name, object Arguments)> Lookups { get; } = [];

    /// <summary>What it was sent, the oldest first.</summary>
    public ConcurrentQueue<JsonElement> Asked { get; } = [];

    protected override async Task AnswerAsync(HttpContext context)
    {
        var (path, headers) = (context.Request.Path.Value!, context.Request.Headers);
        if (headers.Authorization != $"Bearer {Key}" && headers["x-api-key"] != Key)
            context.Response.StatusCode = 401;
        else if (path == "/v1/models/capabilities" && SaysWhatIsLoaded)
            await context.Response.WriteAsJsonAsync(new { data = new[] { new { id = Name, loaded = IsLoaded, load_state = IsLoaded ? "loaded" : "unloaded" }, new { id = "other", loaded = false, load_state = "unloaded" } } });
        else if (path == "/v1/models")
            await context.Response.WriteAsJsonAsync(new { data = new[] { new { id = Name }, new { id = "other" } } });
        else if (path == "/api/tags")
            await context.Response.WriteAsJsonAsync(new { models = new[] { new { name = Name + ":latest" }, new { name = "other:latest" } } });
        else if (path == "/api/ps")
            await context.Response.WriteAsJsonAsync(new { models = IsLoaded ? new[] { new { name = Name + ":latest", model = Name + ":latest" } } : [] });
        else if (path is "/v1/chat/completions" or "/v1/messages" or "/api/chat")
            await SayAsync(context, path);
        else
            context.Response.StatusCode = 404;
    }

    private async Task SayAsync(HttpContext context, string path)
    {
        var asked = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body);
        Asked.Enqueue(asked);
        await Task.Delay(Takes, context.RequestAborted);
        if (TalksNonsense)
        {
            await context.Response.WriteAsync("<html>Welcome!</html>");
            return;
        }
        var mayLook = asked.TryGetProperty("tools", out _) && !asked.TryGetProperty("tool_choice", out _);
        var (text, name, arguments) = mayLook && Lookups.TryDequeue(out var lookup) ? ("", lookup.Name, JsonSerializer.SerializeToNode(lookup.Arguments)) : (Answer, null, null);
        var id = $"call_{Asked.Count}";
        await context.Response.WriteAsJsonAsync(path switch
        {
            "/v1/messages" => new JsonObject
            {
                ["type"] = "message", ["role"] = "assistant", ["stop_reason"] = name is null ? "end_turn" : "tool_use",
                ["content"] = new JsonArray(name is null ? new JsonObject { ["type"] = "text", ["text"] = text } : new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = name, ["input"] = arguments }),
            },
            "/api/chat" => new JsonObject { ["done"] = true, ["message"] = Message(name is null ? null : new JsonObject { ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments } }) },
            _ => new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = Message(name is null ? null : new JsonObject { ["id"] = id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments!.ToJsonString() } }) }) },
        });

        JsonObject Message(JsonObject? call)
        {
            var message = new JsonObject { ["role"] = "assistant", ["content"] = text };
            if (call is not null)
                message["tool_calls"] = new JsonArray(call);
            return message;
        }
    }
}
