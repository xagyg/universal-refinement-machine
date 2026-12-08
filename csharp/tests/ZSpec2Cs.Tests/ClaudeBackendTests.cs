using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Anthropic;

namespace ZSpec2Cs.Tests;

/// <summary>The Claude backend against a fake Messages API that streams server-sent events.</summary>
public class ClaudeBackendTests
{
    static string Sse(string code)
    {
        var events = new (string, JsonObject)[]
        {
            ("message_start", new JsonObject
            {
                ["type"] = "message_start",
                ["message"] = new JsonObject
                {
                    ["id"] = "msg_1", ["type"] = "message", ["role"] = "assistant", ["model"] = "claude-opus-5-5",
                    ["content"] = new JsonArray(), ["stop_reason"] = null, ["stop_sequence"] = null,
                    ["usage"] = new JsonObject { ["input_tokens"] = 10, ["output_tokens"] = 1 },
                },
            }),
            ("content_block_start", new JsonObject
            {
                ["type"] = "content_block_start", ["index"] = 0,
                ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" },
            }),
            ("content_block_delta", new JsonObject
            {
                ["type"] = "content_block_delta", ["index"] = 0,
                ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = $"Here it is.\n```csharp\n{code}```" },
            }),
            ("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 }),
            ("message_delta", new JsonObject
            {
                ["type"] = "message_delta",
                ["delta"] = new JsonObject { ["stop_reason"] = "end_turn", ["stop_sequence"] = null },
                ["usage"] = new JsonObject { ["output_tokens"] = 42 },
            }),
            ("message_stop", new JsonObject { ["type"] = "message_stop" }),
        };
        return string.Concat(events.Select(e => $"event: {e.Item1}\ndata: {e.Item2.ToJsonString()}\n\n"));
    }

    [Fact]
    public void GenerateLoopThroughTheSdk()
    {
        var replies = new Queue<string>([File.ReadAllText(Paths.Impl("queue_lifo.cs")), File.ReadAllText(Paths.Impl("queue_good.cs"))]);
        var seen = new List<(string Path, string? Beta, JsonNode Body)>();
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/");
        http.Start();
        _ = Task.Run(async () =>
        {
            while (http.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await http.GetContextAsync(); } catch { return; }
                var body = JsonNode.Parse(new StreamReader(ctx.Request.InputStream).ReadToEnd())!;
                lock (seen) seen.Add((ctx.Request.Url!.AbsolutePath, ctx.Request.Headers["anthropic-beta"], body));
                var bytes = Encoding.UTF8.GetBytes(Sse(replies.Dequeue()));
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.OutputStream.Write(bytes);
                ctx.Response.Close();
            }
        });
        var logs = new List<string>();
        try
        {
            var client = new AnthropicClient { BaseUrl = $"http://127.0.0.1:{port}", ApiKey = "test-key", MaxRetries = 0 };
            var backend = new ClaudeBackend(client: client);
            var rep = Generator.Generate(Paths.Example("bounded_queue.z"), Path.Combine(Paths.TempDir(), "queue"), backend, log: logs.Add);
            Assert.True(rep.Ok, rep.Summary());
            Assert.Equal(2, rep.Rounds);
        }
        finally { http.Stop(); }
        Assert.True(logs.Any(l => l.Contains("stop=end_turn") && l.Contains("out=42")), string.Join("\n", logs));
        var (path, beta, b) = seen[1];
        Assert.Equal("/v1/messages", path);
        Assert.Contains("server-side-fallback-2026-07-01", beta);
        Assert.Equal("claude-opus-5-5", b["model"]!.GetValue<string>());
        Assert.True(b["stream"]!.GetValue<bool>());
        Assert.Equal("adaptive", b["thinking"]!["type"]!.GetValue<string>());
        Assert.Equal("high", b["output_config"]!["effort"]!.GetValue<string>());
        Assert.Equal("default", b["fallbacks"]!.GetValue<string>());
        var roles = b["messages"]!.AsArray().Select(m => m!["role"]!.GetValue<string>()).ToList();
        Assert.Equal(["user", "assistant", "user"], roles);
        // the assistant turn goes back as the content blocks the model sent
        Assert.Equal("text", b["messages"]![1]!["content"]![0]!["type"]!.GetValue<string>());
    }
}
