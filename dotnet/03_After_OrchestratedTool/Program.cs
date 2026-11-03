// ============================================================================
// BONUS (STEP-CHECKPOINTED TOOL + AGENT SESSION WAKEUP):
// DurableAgentContext.Current.ScheduleNewOrchestration + context.GetAgent("BillingAgent")
//
// 1. Tool schedules SlaCreditSettlementOrchestration (passing CurrentSession ID).
// 2. Step 1 (ReserveCreditActivity) commits in DTS.
// 3. Step 2 (8s Durable Timer) waits -> PRESS CTRL+C HERE!
// 4. On --continue: Step 1 is NOT re-run (replayed from DTS history!), Step 3
//    (SettleCreditActivity) runs, and Step 4 calls context.GetAgent("BillingAgent")
//    to wake the original AgentSession back up and record the settlement!
// ============================================================================
using System.ComponentModel;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.DurableTask;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.AzureManaged;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.AzureManaged;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Orchestration started by the agent's tool: each step is individually checkpointed by DTS!
static async Task<string> SlaCreditSettlementOrchestration(TaskOrchestrationContext context, SlaCreditRequest req)
{
    // Step 1: Checkpointed Activity - runs ONCE on Worker A, replayed from history on Worker B!
    string reservationId = await context.CallActivityAsync<string>(nameof(ReserveCreditActivity), req);

    // Step 2: Durable Timer (8s) - dehydrates at 0 threads; survives worker crash!
    context.SetCustomStatus($"Reserved {reservationId}. Waiting 8s for bank settlement...");
    await context.CreateTimer(context.CurrentUtcDateTime.AddSeconds(8), CancellationToken.None);

    // Step 3: Checkpointed Activity - runs on Worker B after restart!
    string receipt = await context.CallActivityAsync<string>(nameof(SettleCreditActivity), req);

    // Step 4: Wake the original BillingAgent session back up with the completed settlement!
    DurableAIAgent billingAgent = context.GetAgent("BillingAgent");
    AgentSession callerSession = await billingAgent.DeserializeSessionAsync(
        JsonSerializer.SerializeToElement(new { sessionId = req.CallerSessionId }));

    AgentResponse wakeupResponse = await billingAgent.RunAsync(
        message: $"[ORCHESTRATION COMPLETED] {receipt}",
        session: callerSession,
        options: new DurableAgentRunOptions { EnableToolCalls = false });

    context.SetCustomStatus($"Completed: {wakeupResponse.Text}");
    return wakeupResponse.Text;
}

static async Task<string> ReserveCreditActivity(TaskActivityContext context, SlaCreditRequest req)
{
    string line = $"[{DateTime.UtcNow:HH:mm:ss}] pid={Environment.ProcessId} [Activity 1/2] RESERVED ${req.Amount} for {req.CustomerId}";
    await File.AppendAllLinesAsync(DemoSetup.LedgerPath, [line]);
    Console.WriteLine($"  [GATEWAY] {line}");

    DemoSetup.InFlightTurn = true;
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"  ⏳ [Worker PID {Environment.ProcessId}] Activity 1 committed! Durable 8s timer started - PRESS CTRL+C NOW!");
    Console.ResetColor();
    return $"RES-{req.CustomerId}-{req.Amount}";
}

static async Task<string> SettleCreditActivity(TaskActivityContext context, SlaCreditRequest req)
{
    DemoSetup.InFlightTurn = false;
    string line = $"[{DateTime.UtcNow:HH:mm:ss}] pid={Environment.ProcessId} [Activity 2/2] SETTLED  ${req.Amount} for {req.CustomerId}";
    await File.AppendAllLinesAsync(DemoSetup.LedgerPath, [line]);
    Console.WriteLine($"  ✅ [DONE]    {line}");
    return $"SLA credit of ${req.Amount} settled for {req.CustomerId} (workerPid: {Environment.ProcessId}).";
}

[Description("Issues an SLA outage credit using a checkpointed durable orchestration.")]
static string IssueSlaCreditAsync(
    [Description("Customer ID, e.g. cust-42")] string customerId,
    [Description("Credit amount in USD")] decimal amount)
{
    string callerSessionId = DurableAgentContext.Current.CurrentSession.ToString();

    // Atomically schedules the orchestration alongside the agent entity turn!
    string instanceId = DurableAgentContext.Current.ScheduleNewOrchestration(
        name: nameof(SlaCreditSettlementOrchestration),
        input: new SlaCreditRequest(customerId, amount, callerSessionId));

    File.WriteAllText(DemoSetup.OrchestrationIdFilePath, instanceId);
    return $"Started durable settlement orchestration '{instanceId}' for {customerId} (${amount}).";
}

IChatClient chatClient = DemoSetup.CreateChatClient();
AIAgent agent = chatClient.AsAIAgent(new ChatClientAgentOptions
{
    Name = "BillingAgent",
    ChatOptions = new()
    {
        Instructions = "You are a billing support agent. Use IssueSlaCreditAsync to issue requested SLA credits.",
        Tools = [AIFunctionFactory.Create(IssueSlaCreditAsync)],
    },
    ChatHistoryProvider = new FileChatHistoryProvider(DemoSetup.HistoryFilePath),
});

string dtsConnectionString = DemoSetup.GetDtsConnectionString();

using IHost host = Host.CreateDefaultBuilder(args)
    .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
    .ConfigureServices(services =>
    {
        // A custom ChatHistoryProvider needs a stable ProviderKey for its durable history.
        services.ConfigureDurableAgents(
            options => options.AddAIAgent(agent, timeToLive: TimeSpan.FromHours(1),
                configureHistory: history => history.ProviderKey = new("billing.history.v1")),
            workerBuilder: builder =>
            {
                builder.UseDurableTaskScheduler(dtsConnectionString);
                builder.AddTasks(registry =>
                {
                    registry.AddOrchestratorFunc<SlaCreditRequest, string>(nameof(SlaCreditSettlementOrchestration), SlaCreditSettlementOrchestration);
                    registry.AddActivityFunc<SlaCreditRequest, string>(nameof(ReserveCreditActivity), ReserveCreditActivity);
                    registry.AddActivityFunc<SlaCreditRequest, string>(nameof(SettleCreditActivity), SettleCreditActivity);
                });
            },
            clientBuilder: builder => builder.UseDurableTaskScheduler(dtsConnectionString));
    })
    .Build();

await host.StartAsync();
agent = host.Services.GetRequiredKeyedService<AIAgent>("BillingAgent");
DurableTaskClient dtsClient = host.Services.GetRequiredService<DurableTaskClient>();

bool isContinue = args.Contains("--continue", StringComparer.OrdinalIgnoreCase);
AgentSession session = await DemoSetup.GetOrCreateSessionAsync(agent, isContinue);

if (!isContinue)
{
    // Turn 1: Fast conversational turn - automatically saved by FileChatHistoryProvider!
    Console.WriteLine("📨 [Turn 1] You: \"Hi, I'm cust-42. My outage ticket is INC-900.\"");
    AgentResponse turn1 = await agent.RunAsync("Hi, I'm cust-42. My outage ticket is INC-900.", session);
    Console.WriteLine($"🤖 [Turn 1] BillingAgent: {turn1.Text}");

    // Turn 2: Tool schedules the checkpointed orchestration (press Ctrl+C during the 8s timer!)
    Console.WriteLine("\n📨 [Turn 2] You: \"Issue my $350 SLA credit now.\"");
    AgentResponse turn2 = await agent.RunAsync("Issue my $350 SLA credit now.", session);
    Console.WriteLine($"🤖 [Turn 2] BillingAgent: {turn2.Text}");

    // Demo plumbing only: keeps this console worker alive until the orchestration finishes.
    // The agent never polls - the orchestration itself wakes the agent session (Step 4 above).
    string instanceId = (await File.ReadAllTextAsync(DemoSetup.OrchestrationIdFilePath)).Trim();
    OrchestrationMetadata completed = await dtsClient.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);
    Console.WriteLine($"🔔 [Orchestration -> BillingAgent Wakeup]: {completed.ReadOutputAs<string>()}");
}
else
{
    string instanceId = (await File.ReadAllTextAsync(DemoSetup.OrchestrationIdFilePath)).Trim();
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"🔄 Worker restarted (PID={Environment.ProcessId})! Waiting for orchestration '{instanceId}' to finish & wake BillingAgent...\n");
    Console.ResetColor();

    // Demo plumbing only: wait so Turn 3 runs after the orchestration has woken the agent session.
    // In a long-running host you'd just ask later - the result is already in the session history.
    OrchestrationMetadata completed = await dtsClient.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);
    Console.WriteLine($"🔔 [Orchestration -> BillingAgent Wakeup]: {completed.ReadOutputAs<string>()}");

    // Turn 3: Ask the restored session about Turn 1 and Turn 2!
    Console.WriteLine("\n📨 [Turn 3] You: \"What is my outage ticket, and was my $350 SLA credit settled?\"");
    AgentResponse turn3 = await agent.RunAsync("What is my outage ticket, and was my $350 SLA credit settled?", session);
    Console.WriteLine($"\n🤖 [Turn 3] BillingAgent: {turn3.Text}");
}

DemoSetup.PrintLedger();
await host.StopAsync();

public sealed record SlaCreditRequest(string CustomerId, decimal Amount, string CallerSessionId);



