using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

internal static class DemoSetup
{
    public const string SessionKey = "sla-cust-42";
    private static readonly List<PosixSignalRegistration> s_signalRegistrations = [];
    internal static volatile bool InFlightTurn;

    public static string RootDir => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    public static string LedgerPath => Path.Combine(RootDir, "gateway-ledger.log");
    public static string HistoryFilePath => Path.Combine(RootDir, $"chat-history-{SessionKey}.json");
    public static string SessionFilePath => Path.Combine(RootDir, $"session-{SessionKey}.json");
    public static string OrchestrationIdFilePath => Path.Combine(RootDir, $"orchestration-{SessionKey}.txt");

    public static string GetDtsConnectionString()
    {
        InstallHardCrashHandlers();
        string connectionString = ResolveDtsConnectionString();
        PrintDtsBanner(connectionString);
        return connectionString;
    }

    private static string ResolveDtsConnectionString()
    {
        string? env = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim();
        }

        string? endpointEnv = Environment.GetEnvironmentVariable("ENDPOINT");
        if (!string.IsNullOrWhiteSpace(endpointEnv))
        {
            string taskHub = Environment.GetEnvironmentVariable("TASKHUB") ?? "default";
            bool isLocal = endpointEnv.Contains("localhost", StringComparison.OrdinalIgnoreCase)
                || endpointEnv.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
            string auth = isLocal ? "None" : "AzureCli";
            return $"Endpoint={endpointEnv.Trim()};TaskHub={taskHub.Trim()};Authentication={auth}";
        }

        foreach (int port in new[] { 8080, 18080 })
        {
            try
            {
                using System.Net.Sockets.TcpClient tcp = new();
                if (tcp.ConnectAsync("127.0.0.1", port).Wait(TimeSpan.FromMilliseconds(250)))
                {
                    return $"Endpoint=http://localhost:{port};TaskHub=default;Authentication=None";
                }
            }
            catch
            {
            }
        }

        return "Endpoint=http://localhost:8080;TaskHub=default;Authentication=None";
    }

    private static void PrintDtsBanner(string connectionString)
    {
        string endpoint = "http://localhost:8080";
        string taskHub = "default";
        foreach (string part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("Endpoint=", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = part["Endpoint=".Length..];
            }
            else if (part.StartsWith("TaskHub=", StringComparison.OrdinalIgnoreCase))
            {
                taskHub = part["TaskHub=".Length..];
            }
        }

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine($"[DTS: {endpoint} | TaskHub={taskHub}]");
        Console.ResetColor();
    }

    public static void HardCrash()
    {
        if (!InFlightTurn)
        {
            return;
        }

        InFlightTurn = false;
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"\n💥 [PID {Environment.ProcessId}] Process hard-killed (Ctrl+C) mid-execution!");
        Console.ResetColor();
        Console.Out.Flush();
        Process.GetCurrentProcess().Kill();
    }

    private static void InstallHardCrashHandlers()
    {
        Console.CancelKeyPress += static (_, _) => HardCrash();
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => HardCrash();

        if (s_signalRegistrations.Count == 0)
        {
            s_signalRegistrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, static _ => HardCrash()));
            s_signalRegistrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, static _ => HardCrash()));
            s_signalRegistrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGQUIT, static _ => HardCrash()));
        }
    }

    /// <summary>
    /// Creates a new AgentSession (and persists its session handle via SerializeSessionAsync) on the initial run,
    /// or restores the existing AgentSession via DeserializeSessionAsync on --continue.
    /// Official MAF pattern:
    /// - https://github.com/microsoft/agent-framework/blob/main/dotnet/samples/02-agents/Agents/Agent_Step04_3rdPartyChatHistoryStorage/Program.cs
    /// - https://github.com/microsoft/agent-framework-durable-extension/blob/main/dotnet/samples/DurableAgents/ConsoleApps/09_CustomHistoryProvider/Program.cs
    /// </summary>
    public static async Task<AgentSession> GetOrCreateSessionAsync(AIAgent agent, bool isContinue)
    {
        InstallHardCrashHandlers();

        if (!isContinue)
        {
            File.Delete(LedgerPath);
            File.Delete(HistoryFilePath);
            File.Delete(SessionFilePath);

            AgentSession session = await agent.CreateSessionAsync();
            JsonElement serialized = await agent.SerializeSessionAsync(session);
            await File.WriteAllTextAsync(
                SessionFilePath,
                JsonSerializer.Serialize(serialized, new JsonSerializerOptions { WriteIndented = true }));
            return session;
        }

        if (!File.Exists(SessionFilePath))
        {
            throw new InvalidOperationException($"No saved session file found at {SessionFilePath}. Run without --continue first!");
        }

        using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(SessionFilePath));
        return await agent.DeserializeSessionAsync(doc.RootElement.Clone());
    }

    public static IChatClient CreateChatClient()
    {
        InstallHardCrashHandlers();

        string? projectEndpoint = Environment.GetEnvironmentVariable("FOUNDRY_PROJECT_ENDPOINT");
        string? deploymentName = Environment.GetEnvironmentVariable("FOUNDRY_MODEL");
        bool forceOffline = Environment.GetEnvironmentVariable("MAF_DEMO_OFFLINE") == "1";

        IChatClient rawClient;
        if (!forceOffline && !string.IsNullOrWhiteSpace(projectEndpoint) && !string.IsNullOrWhiteSpace(deploymentName))
        {
            string endpoint = new Uri(projectEndpoint).GetLeftPart(UriPartial.Authority);
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"[Model: Azure AI Foundry '{deploymentName}' @ {endpoint}]");
            Console.ResetColor();
            rawClient = new AzureOpenAIClient(new Uri(endpoint), new DefaultAzureCredential())
                .GetChatClient(deploymentName)
                .AsIChatClient();
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine("[Model: Deterministic Offline Billing Model (set FOUNDRY_PROJECT_ENDPOINT & FOUNDRY_MODEL for live LLM)]");
            Console.ResetColor();
            rawClient = new OfflineBillingChatClient()
                .AsBuilder()
                .UseFunctionInvocation()
                .Build();
        }

        // If Ctrl+C triggers IHostApplicationLifetime.ApplicationStopping (e.g., in Git Bash / mintty),
        // kill the process immediately mid-turn instead of allowing graceful IHost shutdown to complete the tool or fail the entity batch.
        return new HardCrashOnCancelChatClient(rawClient);
    }

    public static void PrintLedger()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n--- External Payment Gateway Ledger ({Path.GetFileName(LedgerPath)}) ---");
        if (!File.Exists(LedgerPath) || new FileInfo(LedgerPath).Length == 0)
        {
            Console.WriteLine("  (EMPTY - $0 settled! The in-flight tool call never completed.)");
        }
        else
        {
            foreach (string line in File.ReadAllLines(LedgerPath))
            {
                Console.WriteLine($"  {line}");
            }
        }
        Console.WriteLine("---------------------------------------------------------------");
        Console.ResetColor();
    }
}

/// <summary>
/// Deterministic local IChatClient so the demo works 100% offline or on stage without Wi-Fi/credential dependency.
/// </summary>
internal sealed class OfflineBillingChatClient : IChatClient
{
    public ChatClientMetadata Metadata { get; } = new("OfflineBillingModel");

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        List<ChatMessage> list = [.. messages];
        ChatMessage lastMessage = list.Last();

        // If the tool just returned a FunctionResultContent, summarize it for the user
        FunctionResultContent? latestToolResult = lastMessage.Contents.OfType<FunctionResultContent>().LastOrDefault();
        if (latestToolResult is not null)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                $"Done! {latestToolResult.Result}")));
        }

        string userText = lastMessage.Text ?? string.Empty;

        // Orchestration callback waking the agent session up after background completion
        if (userText.StartsWith("[ORCHESTRATION COMPLETED]", StringComparison.OrdinalIgnoreCase))
        {
            string receipt = userText["[ORCHESTRATION COMPLETED]".Length..].Trim();
            return Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                $"Done! {receipt}")));
        }

        // Turn 1: User introduces themselves and gives outage ticket INC-900
        if (userText.Contains("INC-900", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                "Hello cust-42! I've recorded your outage ticket INC-900. Let me know when you'd like me to issue your SLA credit.")));
        }

        // Turn 3 (--continue): User asks what we remember and whether the $350 credit was settled
        if (userText.Contains("status", StringComparison.OrdinalIgnoreCase) ||
            userText.Contains("was my", StringComparison.OrdinalIgnoreCase))
        {
            bool hasTicket = list.Any(m => (m.Text ?? string.Empty).Contains("INC-900", StringComparison.OrdinalIgnoreCase));
            string? settledMsg = list
                .Where(m => m.Role == ChatRole.Assistant)
                .Select(m => m.Text ?? string.Empty)
                .FirstOrDefault(t => t.Contains("SLA credit of $350 settled", StringComparison.OrdinalIgnoreCase))
                ?? list
                    .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                    .Select(fr => fr.Result?.ToString() ?? string.Empty)
                    .FirstOrDefault(r => r.Contains("SLA credit of $350 settled", StringComparison.OrdinalIgnoreCase));

            if (settledMsg is not null)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    $"Your outage ticket is INC-900, and YES - your $350 SLA credit is settled! ({settledMsg})")));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                hasTicket
                    ? "I remember you are cust-42 with outage ticket INC-900 (from Turn 1), but I have NO record of any $350 SLA credit! Turn 2 was lost when the process crashed."
                    : "I have no record of your session or SLA credit.")));
        }

        // Turn 2: User asks to issue the $350 SLA credit -> invoke the tool!
        string toolName = options?.Tools?.OfType<AIFunction>().FirstOrDefault()?.Name ?? "IssueSlaCreditAsync";
        FunctionCallContent toolCall = new(
            callId: "call_sla_350",
            name: toolName,
            arguments: new Dictionary<string, object?>
            {
                ["customerId"] = "cust-42",
                ["amount"] = 350m,
            });

        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [toolCall])));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ChatResponse response = await this.GetResponseAsync(messages, options, cancellationToken);
        foreach (ChatMessage message in response.Messages)
        {
            yield return new ChatResponseUpdate(message.Role, message.Contents);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

internal sealed class HardCrashOnCancelChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private static CancellationTokenRegistration s_activeReg;

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        DemoSetup.InFlightTurn = true;
        s_activeReg.Dispose();
        s_activeReg = cancellationToken.Register(DemoSetup.HardCrash);
        return base.GetResponseAsync(messages, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        DemoSetup.InFlightTurn = true;
        s_activeReg.Dispose();
        s_activeReg = cancellationToken.Register(DemoSetup.HardCrash);
        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }
}

/// <summary>
/// Standard MAF ChatHistoryProvider that persists conversation messages to a JSON file on disk.
/// Automatically invoked by the MAF pipeline before and after each completed agent turn!
/// See official MAF samples:
/// - https://github.com/microsoft/agent-framework/blob/main/dotnet/samples/02-agents/Agents/Agent_Step04_3rdPartyChatHistoryStorage/Program.cs
/// - https://github.com/microsoft/agent-framework-durable-extension/blob/main/dotnet/samples/DurableAgents/ConsoleApps/09_CustomHistoryProvider/JsonFileChatHistoryProvider.cs
/// </summary>
internal sealed class FileChatHistoryProvider(string filePath) : ChatHistoryProvider
{
    private const string StateKey = "file-chat-history";

    private static readonly JsonSerializerOptions s_jsonOptions = new(AIJsonUtilities.DefaultOptions)
    {
        WriteIndented = true,
    };

    public override IReadOnlyList<string> StateKeys => [StateKey];

    protected override async ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
        InvokingContext context,
        CancellationToken cancellationToken = default)
    {
        DemoSetup.InFlightTurn = true;
        _ = cancellationToken.Register(DemoSetup.HardCrash);

        // Durable Agents require a non-empty session value for every declared StateKey.
        context.Session?.StateBag.SetValue(StateKey, Path.GetFileName(filePath));

        List<ChatMessage> stored = await this.ReadAsync(cancellationToken);
        if (stored.Count > 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkCyan;
            Console.WriteLine($"  📂 [ChatHistoryProvider] Loaded {stored.Count} messages from {Path.GetFileName(filePath)}");
            Console.ResetColor();
        }

        return stored;
    }

    protected override async ValueTask StoreChatHistoryAsync(
        InvokedContext context,
        CancellationToken cancellationToken = default)
    {
        DemoSetup.InFlightTurn = false;
        List<ChatMessage> stored = await this.ReadAsync(cancellationToken);

        stored.AddRange(context.RequestMessages.TakeLast(1).Concat(context.ResponseMessages ?? []));

        await File.WriteAllTextAsync(filePath, JsonSerializer.Serialize(stored, s_jsonOptions), cancellationToken);
        Console.ForegroundColor = ConsoleColor.DarkCyan;
        Console.WriteLine($"  💾 [ChatHistoryProvider] Saved transcript to {Path.GetFileName(filePath)} ({stored.Count} messages total)");
        Console.ResetColor();
    }

    private async Task<List<ChatMessage>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath))
        {
            return [];
        }

        string json = await File.ReadAllTextAsync(filePath, cancellationToken);
        return JsonSerializer.Deserialize<List<ChatMessage>>(json, s_jsonOptions) ?? [];
    }
}
