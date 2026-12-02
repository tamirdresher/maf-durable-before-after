// ============================================================================
// Shared Workflow Demo Helpers (04 & 05; 05 adds the DTS client helpers)
// ============================================================================
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;

public sealed record IncidentTicket(
    [property: JsonPropertyName("incidentId")] string IncidentId,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("requireSecurityAudit")] bool RequireSecurityAudit);

public sealed record RemediationProposal(
    [property: JsonPropertyName("incidentId")] string IncidentId,
    [property: JsonPropertyName("rcaSummary")] string RcaSummary,
    [property: JsonPropertyName("proposedAction")] string ProposedAction);

public sealed record RemediationDecision(
    [property: JsonPropertyName("approved")] bool Approved,
    [property: JsonPropertyName("approvedBy")] string ApprovedBy);

internal static class WorkflowDemoSetup
{
    private static readonly SemaphoreSlim s_fileLock = new(1, 1);
    private static readonly List<PosixSignalRegistration> s_signals = [];
    internal static volatile bool InFlightBranch;

    public static string RootDir => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    public static string LedgerPath => Path.Combine(RootDir, "workflow-ledger.log");
    public static string RunIdFilePath => Path.Combine(RootDir, "workflow-run-id.txt");
    public static string ApprovedMarkerFilePath => Path.Combine(RootDir, "workflow-approved.txt");
    public static string CheckpointDirPath => Path.Combine(RootDir, ".workflow-checkpoints");
    public static string LastCheckpointFilePath => Path.Combine(CheckpointDirPath, "latest-checkpoint.json");

    public static string GetDtsConnectionString()
    {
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

    /// <summary>
    /// Binds a fan-in reduce lambda so it works seamlessly with both InProcessExecution and DurableWorkflowRunner.
    /// </summary>
    public static ExecutorBinding BindFanIn(
        string id,
        Func<string[], CancellationToken, ValueTask<RemediationProposal>> reduceAsync) =>
        new FanInFunctionExecutor(id, reduceAsync);

    public static RemediationDecision PromptOnCallApproval(RemediationProposal? proposal)
    {
        InFlightBranch = true;
        try
        {
            Console.ForegroundColor = ConsoleColor.Magenta;
            Console.WriteLine($"\n  🛑 [HITL RequestPort 'OnCallApproval'] Paused for On-Call Engineer approval!");
            Console.WriteLine($"     Incident: {proposal?.IncidentId ?? "INC-900"}");
            Console.WriteLine($"     Proposed Action: {proposal?.ProposedAction ?? "Rotate mTLS cert & drain gateway-pod-7"}");
            Console.ResetColor();

            if (!Console.IsInputRedirected && Environment.GetEnvironmentVariable("MAF_AUTO_APPROVE") != "1")
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.Write("     Approve remediation? [Press Enter to approve, or Ctrl+C to kill worker while paused]: ");
                Console.ResetColor();
                string? line = Console.ReadLine();
                bool approved = string.IsNullOrWhiteSpace(line) || !line.Trim().StartsWith("n", StringComparison.OrdinalIgnoreCase);
                return new RemediationDecision(Approved: approved, ApprovedBy: $"oncall-sre (pid={Environment.ProcessId})");
            }

            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"     [Auto-approved by oncall-sre on PID {Environment.ProcessId}]");
            Console.ResetColor();
            return new RemediationDecision(Approved: true, ApprovedBy: $"oncall-sre (pid={Environment.ProcessId})");
        }
        finally
        {
            InFlightBranch = false;
        }
    }

    public static async Task WaitWithCrashWindowAsync(string prompt, TimeSpan duration, CancellationToken ct)
    {
        InFlightBranch = true;
        using CancellationTokenRegistration reg = ct.Register(HardCrash);
        try
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"  ⏳ [PID {Environment.ProcessId}] {prompt}");
            Console.ResetColor();
            await Task.Delay(duration, ct);
        }
        finally
        {
            InFlightBranch = false;
        }
    }

    public static void Initialize(bool isContinue)
    {
        Console.CancelKeyPress += static (_, _) => HardCrash();
        if (s_signals.Count == 0)
        {
            s_signals.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, static _ => HardCrash()));
            s_signals.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, static _ => HardCrash()));
            s_signals.Add(PosixSignalRegistration.Create(PosixSignal.SIGQUIT, static _ => HardCrash()));
        }

        if (!isContinue)
        {
            File.Delete(LedgerPath);
            File.Delete(RunIdFilePath);
            File.Delete(ApprovedMarkerFilePath);
            if (Directory.Exists(CheckpointDirPath))
            {
                Directory.Delete(CheckpointDirPath, recursive: true);
            }
        }

        Directory.CreateDirectory(CheckpointDirPath);
    }

    public static async ValueTask<StreamingRun> StartWithCheckpointingAsync(
        Workflow workflow,
        string input,
        CheckpointManager checkpointManager)
    {
        Console.WriteLine($"🚨 Starting Incident Analysis Workflow: \"{input}\"\n");
        return await InProcessExecution.RunStreamingAsync(workflow, input, checkpointManager);
    }

    public static async Task SaveCheckpointInfoAsync(CheckpointInfo checkpoint)
    {
        await File.WriteAllTextAsync(LastCheckpointFilePath, JsonSerializer.Serialize(checkpoint));
        Console.ForegroundColor = ConsoleColor.DarkCyan;
        Console.WriteLine($"  💾 [CheckpointManager] Saved Superstep checkpoint '{checkpoint.CheckpointId[..8]}'");
        Console.ResetColor();
    }

    public static async ValueTask<StreamingRun> ResumeFromLastCheckpointAsync(
        Workflow workflow,
        CheckpointManager checkpointManager)
    {
        CheckpointInfo checkpoint = JsonSerializer.Deserialize<CheckpointInfo>(
            await File.ReadAllTextAsync(LastCheckpointFilePath))!;

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"📂 [CheckpointManager] Loaded Superstep 1 checkpoint '{checkpoint.CheckpointId[..8]}' from disk.");
        Console.WriteLine("⚠️  Notice: Plain MAF checkpoints only at the END of a Superstep!");
        Console.WriteLine("   Because SecurityAuditor crashed mid-Superstep 2, LogsAnalyzer & MetricsAnalyzer");
        Console.WriteLine("   were NOT checkpointed and now execute a SECOND time:\n");
        Console.ResetColor();

        return await InProcessExecution.ResumeStreamingAsync(workflow, checkpoint, checkpointManager);
    }

    public static void HardCrash()
    {
        if (!InFlightBranch)
        {
            return;
        }

        InFlightBranch = false;
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"\n💥 [PID {Environment.ProcessId}] Process hard-killed (Ctrl+C) mid-workflow!");
        Console.ResetColor();
        Console.Out.Flush();
        Process.GetCurrentProcess().Kill();
    }

    public static async Task RecordExecutionAsync(string stepName, string detail)
    {
        string line = $"[{DateTime.UtcNow:HH:mm:ss}] pid={Environment.ProcessId} [{stepName,-23}] {detail}";
        await s_fileLock.WaitAsync();
        try
        {
            await File.AppendAllLinesAsync(LedgerPath, [line]);
        }
        finally
        {
            s_fileLock.Release();
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"  ✅ {line}");
        Console.ResetColor();
    }

    public static async Task SendOfflineApprovalAsync(IServiceProvider services, string runId)
    {
        DurableTaskClient dtsClient = services.GetRequiredService<DurableTaskClient>();
        RemediationDecision decision = new(
            Approved: true,
            ApprovedBy: $"oncall-sre-offline (sent while worker STOPPED, pid={Environment.ProcessId})");

        await dtsClient.RaiseEventAsync(runId, "OnCallApproval", JsonSerializer.Serialize(decision));
        await File.WriteAllTextAsync(ApprovedMarkerFilePath, "true");

        Console.ForegroundColor = ConsoleColor.Magenta;
        Console.WriteLine($"📨 [0 Workers Alive!] Sent 'OnCallApproval' event to DTS for RunId '{runId}' while the worker is STOPPED!");
        Console.WriteLine("   DTS has durably buffered your approval in the orchestration mailbox.");
        Console.WriteLine("   Now start a worker with: dotnet run --project .\\dotnet\\05_After_DurableWorkflow --no-build -- --continue");
        Console.ResetColor();
    }

    public static async Task<string?> WaitForExistingRunAsync(IServiceProvider services, string runId)
    {
        DurableTaskClient dtsClient = services.GetRequiredService<DurableTaskClient>();
        bool approvalSent = File.Exists(ApprovedMarkerFilePath);
        if (approvalSent)
        {
            Console.ForegroundColor = ConsoleColor.Magenta;
            Console.WriteLine("📬 [DTS Mailbox] Found 'OnCallApproval' event that was sent while the worker was STOPPED!");
            Console.ResetColor();
        }

        while (true)
        {
            OrchestrationMetadata? metadata = await dtsClient.GetInstanceAsync(runId, getInputsAndOutputs: true);
            if (metadata is null)
            {
                return null;
            }

            if (!approvalSent && !string.IsNullOrEmpty(metadata.SerializedCustomStatus))
            {
                using JsonDocument statusDoc = JsonDocument.Parse(metadata.SerializedCustomStatus);
                if (statusDoc.RootElement.ValueKind == JsonValueKind.Object &&
                    statusDoc.RootElement.TryGetProperty("pendingEvents", out JsonElement pendingArr) &&
                    pendingArr.ValueKind == JsonValueKind.Array &&
                    pendingArr.GetArrayLength() > 0)
                {
                    JsonElement firstPending = pendingArr[0];
                    string eventName = firstPending.GetProperty("eventName").GetString() ?? "OnCallApproval";
                    RemediationProposal? proposal = null;
                    if (firstPending.TryGetProperty("input", out JsonElement inputElem) &&
                        inputElem.ValueKind == JsonValueKind.String &&
                        inputElem.GetString() is { } rawInput)
                    {
                        try
                        {
                            proposal = JsonSerializer.Deserialize<RemediationProposal>(rawInput);
                        }
                        catch
                        {
                        }
                    }

                    RemediationDecision decision = PromptOnCallApproval(proposal);
                    await dtsClient.RaiseEventAsync(runId, eventName, JsonSerializer.Serialize(decision));
                    approvalSent = true;
                }
            }

            if (metadata.RuntimeStatus == OrchestrationRuntimeStatus.Completed)
            {
                if (metadata.SerializedOutput is null)
                {
                    return null;
                }

                using JsonDocument doc = JsonDocument.Parse(metadata.SerializedOutput);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("result", out JsonElement resProp))
                {
                    return resProp.GetString();
                }

                return metadata.SerializedOutput;
            }

            if (metadata.RuntimeStatus is OrchestrationRuntimeStatus.Failed or OrchestrationRuntimeStatus.Terminated)
            {
                throw new InvalidOperationException($"Workflow '{runId}' ended with status {metadata.RuntimeStatus}: {metadata.FailureDetails?.ErrorMessage}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    public static void PrintLedger()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n--- Workflow Execution Ledger ({Path.GetFileName(LedgerPath)}) ---");
        if (!File.Exists(LedgerPath))
        {
            Console.WriteLine("  (EMPTY)");
        }
        else
        {
            foreach (string line in File.ReadAllLines(LedgerPath))
            {
                Console.WriteLine($"  {line}");
            }
        }
        Console.WriteLine("-------------------------------------------------------------------");
        Console.ResetColor();
    }

    private sealed class FanInFunctionExecutor(
        string id,
        Func<string[], CancellationToken, ValueTask<RemediationProposal>> reduceAsync) : Executor<string[], RemediationProposal>(id)
    {
        private readonly List<string> _buffered = [];

        protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocolBuilder) =>
            base.ConfigureProtocol(protocolBuilder)
                .ConfigureRoutes(routes => routes.AddHandler<string>(this.OnSingleAsync));

        public override async ValueTask<RemediationProposal> HandleAsync(
            string[] findings,
            IWorkflowContext context,
            CancellationToken cancellationToken = default)
        {
            return await reduceAsync(findings, cancellationToken);
        }

        private ValueTask OnSingleAsync(string finding, IWorkflowContext context, CancellationToken ct = default)
        {
            this._buffered.Add(finding);
            return ValueTask.CompletedTask;
        }

        protected override async ValueTask OnMessageDeliveryFinishedAsync(
            IWorkflowContext context,
            CancellationToken cancellationToken = default)
        {
            if (this._buffered.Count > 0)
            {
                string[] items = [.. this._buffered];
                this._buffered.Clear();
                RemediationProposal proposal = await reduceAsync(items, cancellationToken);
                await context.SendMessageAsync(proposal, cancellationToken: cancellationToken);
            }
        }
    }
}
