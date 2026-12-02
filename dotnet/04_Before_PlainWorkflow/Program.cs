// ============================================================================
// BEFORE: Plain MAF Workflow (Dynamic Fan-Out / Map-Reduce + CheckpointManager)
// Uses FunctionExecutor lambdas; the fan-in reducer is bound with WorkflowDemoSetup.BindFanIn
// ============================================================================
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

// 1. Triage step (Map Splitter): parses the incident & dynamically selects which branches run
ExecutorBinding triage = new FunctionExecutor<string, IncidentTicket>("TriageIncident", async (message, _, ct) =>
{
    IncidentTicket ticket = new(
        IncidentId: "INC-900",
        Summary: message,
        RequireSecurityAudit: message.Contains("TLS", StringComparison.OrdinalIgnoreCase));

    await WorkflowDemoSetup.RecordExecutionAsync(
        "1. TriageIncident",
        $"Dynamically routed {ticket.IncidentId} -> [LogsAnalyzer, MetricsAnalyzer, SecurityAuditor]");
    return ticket;
});

// 2a. Fast Branch #1 (~1s): Analyzes gateway error logs
ExecutorBinding logsAnalyzer = new FunctionExecutor<IncidentTicket, string>("LogsAnalyzer", async (ticket, _, ct) =>
{
    await Task.Delay(TimeSpan.FromSeconds(1), ct);
    await WorkflowDemoSetup.RecordExecutionAsync("2a. LogsAnalyzer", "Found 42 HTTP 503 errors on gateway-pod-7 (1s)");
    return $"[LogsAnalyzer] {ticket.IncidentId}: 42 HTTP 503 errors on gateway-pod-7.";
});

// 2b. Fast Branch #2 (~1s): Analyzes connection-pool metrics
ExecutorBinding metricsAnalyzer = new FunctionExecutor<IncidentTicket, string>("MetricsAnalyzer", async (ticket, _, ct) =>
{
    await Task.Delay(TimeSpan.FromSeconds(1), ct);
    await WorkflowDemoSetup.RecordExecutionAsync("2b. MetricsAnalyzer", "Detected connection-pool exhaustion 99.8% (1s)");
    return $"[MetricsAnalyzer] {ticket.IncidentId}: Connection pool at 99.8% saturation.";
});

// 2c. Slow Branch #3 (8s): Deep CVE & mTLS security scan (window to press Ctrl+C!)
ExecutorBinding securityAuditor = new FunctionExecutor<IncidentTicket, string>("SecurityAuditor", async (ticket, _, ct) =>
{
    await WorkflowDemoSetup.WaitWithCrashWindowAsync(
        $"[2c. SecurityAuditor] Running 8s deep CVE & mTLS audit for {ticket.IncidentId}... (PRESS CTRL+C NOW!)",
        TimeSpan.FromSeconds(8),
        ct);
    await WorkflowDemoSetup.RecordExecutionAsync("2c. SecurityAuditor", "Verified 0 token leaks; mTLS cert rotation triggered pool reset (8s)");
    return $"[SecurityAuditor] {ticket.IncidentId}: 0 token leaks; mTLS cert rotation triggered pool reset.";
});

// 3. Fan-In Reduce step: merges findings from all parallel branches into a RemediationProposal
ExecutorBinding synthesizer = WorkflowDemoSetup.BindFanIn("RootCauseSynthesizer", async (findings, ct) =>
{
    await WorkflowDemoSetup.RecordExecutionAsync("3. RootCauseSynthesizer", $"Reduced {findings.Length} branch findings into RemediationProposal");
    return new RemediationProposal(
        IncidentId: "INC-900",
        RcaSummary: string.Join(" | ", findings),
        ProposedAction: "Rotate mTLS certificate & drain gateway-pod-7");
});

// 4. Human-in-the-Loop RequestPort: pauses workflow for On-Call Engineer approval!
RequestPort<RemediationProposal, RemediationDecision> onCallApproval =
    RequestPort.Create<RemediationProposal, RemediationDecision>("OnCallApproval");

// 5. Remediation step: executes the approved action and returns the final workflow output
ExecutorBinding executeRemediation = new FunctionExecutor<RemediationDecision, string>("ExecuteRemediation", async (decision, _, ct) =>
{
    string outcome = decision.Approved
        ? $"Remediation EXECUTED for INC-900 (approved by {decision.ApprovedBy}): rotated mTLS cert & drained gateway-pod-7."
        : $"Remediation ABORTED by {decision.ApprovedBy}.";

    await WorkflowDemoSetup.RecordExecutionAsync("4. ExecuteRemediation", outcome);
    return outcome;
});

// Build workflow "IncidentAnalysis" (graph of executors + edges):
//
//                         [1. TriageIncident]
//                                  |
//               dynamic fan-out (AddFanOutEdge)
//           +----------------------+-----------------------+
//           |                      |                       |
//   [2a. LogsAnalyzer]   [2b. MetricsAnalyzer]   [2c. SecurityAuditor]
//         (1s)                   (1s)                    (8s)
//           |                      |                       |
//           +----------------------+-----------------------+
//       fan-in barrier (AddFanInBarrierEdge): waits for ALL branches
//                                  |
//                      [3. RootCauseSynthesizer]
//                                  |
//                         <OnCallApproval>   RequestPort: pauses for human approval
//                                  |
//                       [4. ExecuteRemediation]  --> workflow output
//
// SecurityAuditor runs only when the ticket sets RequireSecurityAudit (targetSelector).
Workflow workflow = new WorkflowBuilder(triage)
    .WithName("IncidentAnalysis")
    .AddFanOutEdge(
        triage,
        [logsAnalyzer, metricsAnalyzer, securityAuditor],
        targetSelector: (IncidentTicket? ticket, int _) => ticket?.RequireSecurityAudit == true ? [0, 1, 2] : [0, 1])
    .AddFanInBarrierEdge([logsAnalyzer, metricsAnalyzer, securityAuditor], synthesizer)
    .AddEdge(synthesizer, onCallApproval)
    .AddEdge(onCallApproval, executeRemediation)
    .WithOutputFrom(executeRemediation)
    .Build();

// --- Everything above this line is 100% IDENTICAL in 05_After_DurableWorkflow! ---

bool isApproveOnly = args.Contains("--approve", StringComparer.OrdinalIgnoreCase);
if (isApproveOnly)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine("❌ [0 Workers Alive] Cannot send 'OnCallApproval' while the Plain MAF process is stopped!");
    Console.WriteLine("   Plain MAF's InProcessExecution has no durable external event mailbox when the process is down.");
    Console.ResetColor();
    return;
}

bool isContinue = args.Contains("--continue", StringComparer.OrdinalIgnoreCase);
WorkflowDemoSetup.Initialize(isContinue);

using FileSystemJsonCheckpointStore checkpointStore = new(new DirectoryInfo(WorkflowDemoSetup.CheckpointDirPath));
CheckpointManager checkpointManager = CheckpointManager.CreateJson(checkpointStore);

const string Input = "INC-900: SEV1 Gateway 503 Outage (Suspected Auth/TLS Spike)";

await using StreamingRun run = !isContinue
    ? await WorkflowDemoSetup.StartWithCheckpointingAsync(workflow, Input, checkpointManager)
    : await WorkflowDemoSetup.ResumeFromLastCheckpointAsync(workflow, checkpointManager);

await foreach (WorkflowEvent evt in run.WatchStreamAsync())
{
    switch (evt)
    {
        case SuperStepCompletedEvent stepEvt when stepEvt.CompletionInfo?.Checkpoint is { } cp:
            await WorkflowDemoSetup.SaveCheckpointInfoAsync(cp);
            break;

        case RequestInfoEvent requestEvt:
            _ = requestEvt.Request.TryGetDataAs<RemediationProposal>(out RemediationProposal? proposal);
            RemediationDecision decision = WorkflowDemoSetup.PromptOnCallApproval(proposal);
            await run.SendResponseAsync(requestEvt.Request.CreateResponse(decision));
            break;

        case WorkflowOutputEvent output:
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"\n🎉 Workflow Completed!\n   {output.Data}");
            Console.ResetColor();
            break;
    }
}

WorkflowDemoSetup.PrintLedger();

