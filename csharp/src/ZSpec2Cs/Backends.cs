// The two LLM backends: Claude through the official Anthropic C# SDK, and a local model
// served by Ollama (POST /api/chat).
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace ZSpec2Cs;

/// <summary>Claude via the Anthropic SDK: adaptive thinking, effort, streamed, with
/// server-side refusal fallbacks.</summary>
public sealed class ClaudeBackend(string model = Generator.DefaultModel, string effort = "high", AnthropicClient? client = null) : ILlmBackend
{
    readonly AnthropicClient client = client ?? new AnthropicClient();
    public string Model { get; } = model;

    static Effort ParseEffort(string e) => e switch
    {
        "low" => Effort.Low,
        "medium" => Effort.Medium,
        "xhigh" => Effort.Xhigh,
        "max" => Effort.Max,
        _ => Effort.High,
    };

    public (string Text, object? Raw) Complete(List<ChatMessage> messages, Action<string> log)
    {
        var msgs = new List<BetaMessageParam>();
        foreach (var m in messages)
        {
            if (m.Role == "user") msgs.Add(new BetaUserMessageParam { Content = m.Content });
            else if (m.Raw is List<BetaContentBlockParam> blocks) msgs.Add(new BetaAssistantMessageParam { Content = blocks });
            else msgs.Add(new BetaAssistantMessageParam { Content = m.Content });
        }
        var p = new MessageCreateParams
        {
            Model = Model,
            MaxTokens = 64000,
            System = Generator.SystemPrompt,
            Messages = msgs,
            Thinking = new BetaThinkingConfigAdaptive(),
            OutputConfig = new BetaOutputConfig { Effort = ParseEffort(effort) },
            CacheControl = new BetaCacheControlEphemeral(),
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
        };
        BetaMessage msg = client.Beta.Messages.CreateStreaming(p).Aggregate().GetAwaiter().GetResult();
        string? stop = msg.StopReason?.Raw();
        log($"  model={msg.Model.Raw()} stop={stop} in={msg.Usage.InputTokens} out={msg.Usage.OutputTokens}");
        if (stop == "refusal")
            throw new InvalidOperationException("the model declined the request");
        string text = string.Concat(msg.Content.Select(b => b.TryPickText(out var t) ? t!.Text : ""));
        // keep every block (thinking included) unchanged for the next request
        var raw = msg.Content.Select(b => new BetaContentBlockParam(b.Json)).ToList();
        return (text, raw);
    }
}

/// <summary>A local model served by Ollama. Base class library only.</summary>
public sealed class OllamaBackend : ILlmBackend
{
    public string Model { get; }
    public string Url { get; }
    public int NumCtx { get; }
    /// <summary>Temperature for round 1; each repair round adds TemperatureStep, up to TemperatureCap.</summary>
    public double StartTemperature { get; }
    public double Temperature { get; private set; }
    public const double TemperatureStep = 0.2, TemperatureCap = 0.8;
    readonly HttpClient http;

    public OllamaBackend(string model = Generator.DefaultOllamaModel, string? url = null, int numCtx = 32768, int timeoutSeconds = 1800,
                         double temperature = 0.2)
    {
        Model = model;
        StartTemperature = Temperature = temperature;
        string u = (url ?? Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://localhost:11434").TrimEnd('/');
        if (u.Length == 0) u = "http://localhost:11434";
        if (!u.StartsWith("http://") && !u.StartsWith("https://")) u = "http://" + u;
        // OLLAMA_HOST is often a bind address like 0.0.0.0 with no port
        u = u.Replace("//0.0.0.0", "//127.0.0.1");
        if (!Regex.IsMatch(u, @":\d+$")) u += ":11434";
        Url = u;
        NumCtx = numCtx;
        http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
    }

    /// <summary>Each repair round runs hotter, so a stuck model tries something different.</summary>
    public double? SetRound(int round)
    {
        Temperature = Math.Round(Math.Min(StartTemperature + TemperatureStep * (round - 1),
                                          Math.Max(StartTemperature, TemperatureCap)), 2);
        return Temperature;
    }

    public (string Text, object? Raw) Complete(List<ChatMessage> messages, Action<string> log)
    {
        var msgs = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = Generator.SystemPrompt } };
        foreach (var m in messages) msgs.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content });
        var body = new JsonObject
        {
            ["model"] = Model,
            ["messages"] = msgs,
            ["stream"] = false,
            ["options"] = new JsonObject { ["num_ctx"] = NumCtx, ["temperature"] = Temperature },
        };
        HttpResponseMessage resp;
        try
        {
            resp = http.PostAsync(Url + "/api/chat", new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"))
                .GetAwaiter().GetResult();
        }
        catch (HttpRequestException e)
        {
            throw new InvalidOperationException($"cannot reach Ollama at {Url} ({e.Message}); is it running? (ollama serve)");
        }
        string text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!resp.IsSuccessStatusCode)
        {
            string hint = (int)resp.StatusCode == 404 ? $" (is the model pulled? run: ollama pull {Model})" : "";
            throw new InvalidOperationException($"Ollama returned HTTP {(int)resp.StatusCode}: {(text.Length > 500 ? text[..500] : text)}{hint}");
        }
        var data = JsonNode.Parse(text)!;
        string content = data["message"]?["content"]?.GetValue<string>() ?? "";
        long? inTok = data["prompt_eval_count"]?.GetValue<long>();
        long? outTok = data["eval_count"]?.GetValue<long>();
        log($"  model={Model} (ollama) in={inTok} out={outTok}");
        if (inTok >= NumCtx)
            log($"  warning: the prompt filled the {NumCtx}-token context; raise --num-ctx");
        return (content, null);
    }
}
