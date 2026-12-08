using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace ZSpec2Cs.Tests;

/// <summary>End-to-end generate loop with fake models (no network).</summary>
public class GeneratorTests
{
    sealed class FakeBackend(IEnumerable<string> replies) : ILlmBackend
    {
        readonly Queue<string> replies = new(replies);
        public List<List<ChatMessage>> Requests { get; } = [];
        public string Model => "fake-model";

        public (string Text, object? Raw) Complete(List<ChatMessage> messages, Action<string> log)
        {
            Requests.Add([.. messages]);
            return ($"Here it is.\n```csharp\n{replies.Dequeue()}```", null);
        }
    }

    static string Impl(string name) => File.ReadAllText(Paths.Impl(name));

    [Fact]
    public void RepairLoop()
    {
        string good = Impl("queue_good.cs");
        var backend = new FakeBackend([Impl("queue_lifo.cs"), good]);
        var outDir = Path.Combine(Paths.TempDir(), "queue");
        var rep = Generator.Generate(Paths.Example("bounded_queue.z"), outDir, backend, log: _ => { });
        Assert.True(rep.Ok, rep.Summary());
        Assert.Equal(2, rep.Rounds);
        Assert.Equal(good, File.ReadAllText(Path.Combine(outDir, "Queue.cs")));
        Assert.True(File.Exists(Path.Combine(outDir, "bounded_queue.z")));
        Assert.Contains("<OutputType>Library</OutputType>", File.ReadAllText(Path.Combine(outDir, "queue.csproj")));
        var second = backend.Requests[1];
        Assert.Equal("user", second[^1].Role);
        Assert.Contains("head items", second[^1].Content);
    }

    [Fact]
    public void CompileErrorsGoBackToTheModel()
    {
        var backend = new FakeBackend(["public class Queue { int x = \"oops\"; }", Impl("queue_good.cs")]);
        var rep = Generator.Generate(Paths.Example("bounded_queue.z"), Path.Combine(Paths.TempDir(), "q"), backend, log: _ => { });
        Assert.True(rep.Ok, rep.Summary());
        Assert.Contains("CS0029", backend.Requests[1][^1].Content);
    }

    [Fact]
    public void OllamaBackend()
    {
        var replies = new Queue<string>([Impl("queue_lifo.cs"), Impl("queue_good.cs")]);
        var seen = new List<(string Path, JsonNode Body)>();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var http = new HttpListener();
        listener.Stop();
        http.Prefixes.Add($"http://127.0.0.1:{port}/");
        http.Start();
        var server = Task.Run(async () =>
        {
            while (http.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await http.GetContextAsync(); } catch { return; }
                var body = JsonNode.Parse(new StreamReader(ctx.Request.InputStream).ReadToEnd())!;
                lock (seen) seen.Add((ctx.Request.Url!.AbsolutePath, body));
                var output = new JsonObject
                {
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = $"```csharp\n{replies.Dequeue()}```" },
                    ["done"] = true, ["prompt_eval_count"] = 100, ["eval_count"] = 50,
                };
                var bytes = Encoding.UTF8.GetBytes(output.ToJsonString());
                ctx.Response.ContentType = "application/json";
                ctx.Response.OutputStream.Write(bytes);
                ctx.Response.Close();
            }
        });
        try
        {
            var backend = new OllamaBackend("qwen3-coder", $"127.0.0.1:{port}");
            var rep = Generator.Generate(Paths.Example("bounded_queue.z"), Path.Combine(Paths.TempDir(), "queue"), backend, log: _ => { });
            Assert.True(rep.Ok, rep.Summary());
            Assert.Equal(2, rep.Rounds);
        }
        finally { http.Stop(); }
        var (path, b) = seen[1];
        Assert.Equal("/api/chat", path);
        Assert.Equal("qwen3-coder", b["model"]!.GetValue<string>());
        Assert.False(b["stream"]!.GetValue<bool>());
        Assert.Equal(["system", "user", "assistant", "user"], b["messages"]!.AsArray().Select(m => m!["role"]!.GetValue<string>()));
        Assert.Equal(32768, b["options"]!["num_ctx"]!.GetValue<int>());
    }

    [Fact]
    public void OllamaUrlForms()
    {
        Assert.Equal("http://127.0.0.1:11434", new OllamaBackend(url: "0.0.0.0").Url);
        Assert.Equal("http://myhost:8080", new OllamaBackend(url: "myhost:8080/").Url);
        Assert.Equal("https://x.example:11434", new OllamaBackend(url: "https://x.example").Url);
    }

    [Fact]
    public void DriverAnnotationAndMainRequired()
    {
        var spec = Spec.LoadFile(Paths.Example("guess_game.z"));
        Assert.StartsWith("GuessingGame.", spec.Driver);
        Assert.Contains("You got it in", spec.Driver);
        Assert.Contains("s? at random", Generator.DriverPrompt(spec));
        string noMain = Impl("guess_good.cs"), withMain = Impl("guess_with_main.cs");
        Assert.False(Generator.HasMain(noMain));
        Assert.True(Generator.HasMain(withMain));
        var backend = new FakeBackend([noMain, withMain]);
        var outDir = Path.Combine(Paths.TempDir(), "guess_game");
        var rep = Generator.Generate(Paths.Example("guess_game.z"), outDir, backend, log: _ => { });
        Assert.True(rep.Ok, rep.Summary());
        Assert.Equal(2, rep.Rounds);
        Assert.Contains("<driver>", backend.Requests[0][0].Content);
        Assert.Contains("missing the class Program", backend.Requests[1][^1].Content);
        Assert.Contains("<OutputType>Exe</OutputType>", File.ReadAllText(Path.Combine(outDir, "guess_game.csproj")));
    }

    [Fact]
    public void NoDriverNoMain()
    {
        var backend = new FakeBackend([Impl("queue_good.cs")]);
        var rep = Generator.Generate(Paths.Example("bounded_queue.z"), Path.Combine(Paths.TempDir(), "q"), backend, maxRounds: 1, log: _ => { });
        Assert.True(rep.Ok, rep.Summary());
        Assert.DoesNotContain("Main()", backend.Requests[0][0].Content);
    }

    [Fact]
    public void PromptShowsTheCSharpInterface()
    {
        var spec = Spec.LoadFile(Paths.Example("birthday_book.z"));
        var text = Generator.InterfaceText(spec);
        Assert.Contains("public Dictionary<string, object?> RAddBirthday(string name, string date)", text);
        Assert.Contains("\"birthday\": (NAME -+> DATE)  (Dictionary<string, string>)", text);
        var q = Generator.InterfaceText(Spec.LoadFile(Paths.Example("bounded_queue.z")));
        Assert.Contains("public static class Constants", q);
        Assert.Contains("public void Join(string x)", q);
    }

    [Fact]
    public void ObjectZPromptAndRepair()
    {
        var backend = new FakeBackend([Impl("bank_partial_transfer.cs"), Impl("bank_good.cs")]);
        var outDir = Path.Combine(Paths.TempDir(), "bank");
        var logs = new List<string>();
        var rep = Generator.Generate(Paths.Example("bank.oz"), outDir, backend, log: logs.Add);
        Assert.True(rep.Ok, rep.Summary());
        Assert.Equal(2, rep.Rounds);
        var first = backend.Requests[0][0].Content;
        Assert.Contains("Object-Z specification", first);
        Assert.Contains("Object-Z rules", first);
        Assert.Contains("public class Savings : Account", first);
        Assert.Contains("Bank.Transfer: explicit precondition", first);
        Assert.Contains("changed the state before refusing", backend.Requests[1][^1].Content);
        var passed = logs.First(m => m.Contains("PASS"));
        Assert.DoesNotContain("(0 steps", passed);
    }
}
