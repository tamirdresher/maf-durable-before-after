// ============================================================================
// AFTER: MAF + Durable Extension (100% Same Agent, Tool & ChatHistoryProvider)
// ============================================================================
using System.ComponentModel;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.DurableTask;
using Microsoft.DurableTask.Client.AzureManaged;
using Microsoft.DurableTask.Worker.AzureManaged;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[Description("Issues an SLA outage credit to a customer account and waits for bank settlement.")]
static async Task<string> IssueSlaCreditAsync(
    [Description("Customer ID, e.g. cust-42")] string customerId,
    [Description("Credit amount in USD")] decimal amount)
{
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"  ⏳ [PID {Environment.ProcessId}] Contacting bank & waiting 8s to settle ${amount} credit for {customerId}... (PRESS CTRL+C NOW!)");
    Console.ResetColor();

    await Task.Delay(TimeSpan.FromSeconds(8));

    string settledLine = $"[{DateTime.UtcNow:HH:mm:ss}] pid={Environment.ProcessId} SETTLED ${amount} for {customerId}";
    await File.AppendAllLinesAsync(DemoSetup.LedgerPath, [settledLine]);
    Console.WriteLine($"  ✅ {settledLine}");

    return $"SLA credit of ${amount} settled for {customerId} (workerPid: {Environment.ProcessId}).";
}

// Create standard MAF agent with 1 tool AND a persistent ChatHistoryProvider
// Pattern from official MAF samples:
// - https://github.com/microsoft/agent-framework/blob/main/dotnet/samples/02-agents/Agents/Agent_Step04_3rdPartyChatHistoryStorage/Program.cs
// - https://github.com/microsoft/agent-framework-durable-extension/blob/main/dotnet/samples/DurableAgents/ConsoleApps/09_CustomHistoryProvider/Program.cs
IChatClient chatClient = DemoSetup.CreateChatClient();
AIAgent agent = chatClient.AsAIAgent(new ChatClientAgentOptions
{
    Name = "BillingAgent",
    ChatOptions = new()
    {
        Instructions = "You are a billing support agent. Use IssueSlaCreditAsync to issue requested SLA credits.",
        Tools = [AIFunctionFactory.Create(IssueSlaCreditAsync)],
    },
    // Note: By default, ChatHistoryProvider saves at the end of a completed turn.
    // Even if you set RequirePerServiceCallChatHistoryPersistence = true (PerServiceCallChatHistoryPersistingChatClient),
    // crashing mid-tool saves a dangling FunctionCallContent with no matching FunctionResultContent,
    // which still loses the in-flight tool work and causes OpenAI/Foundry to reject the next turn with HTTP 400!
    ChatHistoryProvider = new FileChatHistoryProvider(DemoSetup.HistoryFilePath),
});

// --- Everything above this line is 100% IDENTICAL to 01_Before_PlainMaf! ---

// === THE ONLY ADDITION: Host the agent with ConfigureDurableAgents ===
// A custom ChatHistoryProvider needs a stable ProviderKey for its durable history.
string dtsConnectionString = DemoSetup.GetDtsConnectionString();

using IHost host = Host.CreateDefaultBuilder(args)
    .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
    .ConfigureServices(services => services.ConfigureDurableAgents(
        options => options.AddAIAgent(agent, timeToLive: TimeSpan.FromHours(1),
            configureHistory: history => history.ProviderKey = new("billing.history.v1")),
        workerBuilder: builder => builder.UseDurableTaskScheduler(dtsConnectionString),
        clientBuilder: builder => builder.UseDurableTaskScheduler(dtsConnectionString)))
    .Build();

await host.StartAsync();
agent = host.Services.GetRequiredKeyedService<AIAgent>("BillingAgent");
// =====================================================================

// --- Everything below this line is ALSO 100% IDENTICAL to 01_Before_PlainMaf! ---

// CreateSessionAsync + SerializeSessionAsync / DeserializeSessionAsync (standard MAF session resume pattern):
bool isContinue = args.Contains("--continue", StringComparer.OrdinalIgnoreCase);
AgentSession session = await DemoSetup.GetOrCreateSessionAsync(agent, isContinue);

if (!isContinue)
{
    // Turn 1: Fast conversational turn - automatically saved by FileChatHistoryProvider!
    Console.WriteLine("📨 [Turn 1] You: \"Hi, I'm cust-42. My outage ticket is INC-900.\"");
    AgentResponse turn1 = await agent.RunAsync("Hi, I'm cust-42. My outage ticket is INC-900.", session);
    Console.WriteLine($"🤖 [Turn 1] BillingAgent: {turn1.Text}");

    // Turn 2: Long-running tool call - press Ctrl+C during the 8s wait!
    Console.WriteLine("\n📨 [Turn 2] You: \"Issue my $350 SLA credit now.\"");
    AgentResponse turn2 = await agent.RunAsync("Issue my $350 SLA credit now.", session);
    Console.WriteLine($"🤖 [Turn 2] BillingAgent: {turn2.Text}");
}
else
{
    // Restarted after crash: FileChatHistoryProvider loads chat-history-sla-cust-42.json automatically!
    Console.WriteLine("\n📨 [Turn 3] You: \"What is my outage ticket, and was my $350 SLA credit settled?\"");
    AgentResponse turn3 = await agent.RunAsync("What is my outage ticket, and was my $350 SLA credit settled?", session);
    Console.WriteLine($"\n🤖 [Turn 3] BillingAgent: {turn3.Text}");
}

DemoSetup.PrintLedger();
await host.StopAsync();
