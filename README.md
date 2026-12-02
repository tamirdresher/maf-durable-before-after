# MAF Durable Extension: Before and After Samples

This repo contains small before and after samples for the Microsoft Agent Framework (MAF) Durable Extension in .NET and Python.

The goal is to show the difference between saving state (like a `ChatHistoryProvider` or a workflow `CheckpointManager`) and durable execution when a process crashes in the middle of work.

## Prerequisites

> [!IMPORTANT]
> If `DURABLE_TASK_SCHEDULER_CONNECTION_STRING` is already set in your environment (for example, a user-level variable pointing at a real Azure scheduler), the durable samples use it, even when the local emulator is running. To force the local emulator, set it in the current shell:
>
> ```powershell
> $env:DURABLE_TASK_SCHEDULER_CONNECTION_STRING = "Endpoint=http://localhost:8080;TaskHub=default;Authentication=None"
> ```
>
> The durable samples (`02`, `03`, `05` and `python/02_after_durable_maf.py`) print the scheduler they use at startup, for example `[DTS: http://localhost:8080 | TaskHub=default]`. It is the first output line (in `02` and `03` it follows the `[Model: ...]` line).

1. Configure a Durable Task Scheduler (DTS) backend (choose **Option A: Real Azure DTS** or **Option B: Local Docker Emulator**):

   * **Option A: Connect to a real Azure Durable Task Scheduler** (requires `az login` and the `Durable Task Data Contributor` role on the scheduler/task hub):

     ```powershell
     $env:DURABLE_TASK_SCHEDULER_CONNECTION_STRING = "Endpoint=https://<scheduler-name>.<region>.durabletask.io;TaskHub=<taskhub-name>;Authentication=AzureCli"
     ```

   * **Option B: Start the local DTS emulator in Docker** (used automatically when `DURABLE_TASK_SCHEDULER_CONNECTION_STRING` is not set):

     ```powershell
     docker run -d --name dts-emulator -p 8080:8080 -p 8082:8082 mcr.microsoft.com/dts/dts-emulator:latest
     ```

     The local emulator listens on `http://localhost:8080` and exposes the dashboard at `http://localhost:8082`. In the dashboard, **Orchestrations** shows the `03` and `05` runs and **Agents** lists the `BillingAgent` sessions. Their Timeline stays empty because `FileChatHistoryProvider`, not the agent entity, owns the transcript.

2. Build the .NET 10 solution. All packages, including the GA `Microsoft.Agents.AI.DurableTask` `1.16.0`, restore from nuget.org:

```powershell
dotnet build .\MafDurableDemo.sln
```

Note on LLM configuration: If `FOUNDRY_PROJECT_ENDPOINT` and `FOUNDRY_MODEL` are set in your environment, the .NET agent samples will use your Azure AI Foundry deployment. If they are not set, `DemoSetup.cs` falls back to a local mock chat client that calls the exact same tool so you can run everything offline. Set `MAF_DEMO_OFFLINE=1` to force the mock even when they are set. The Python samples have no offline mode: they require both variables and sign in with `az login` (`AzureCliCredential`).

---

## Part 1: Single Agent and Tool (ChatHistoryProvider vs. Durable Agent)

Both `01_Before_PlainMaf` and `02_After_DurableMaf` use the exact same `BillingAgent`, the same `IssueSlaCreditAsync` tool (which waits 8 seconds to simulate bank settlement before writing to `gateway-ledger.log`), and the same `FileChatHistoryProvider` (which saves completed turns to `chat-history-sla-cust-42.json`).

The only code difference in `02_After_DurableMaf/Program.cs` is registering the agent with `services.ConfigureDurableAgents(...)`, including the `ProviderKey` described below.

Because the agent uses a custom `ChatHistoryProvider`, Durable Agents (`Microsoft.Agents.AI.DurableTask` `1.16.0`) need two small things that plain MAF ignores:
* The registration sets a stable provider key: `configureHistory: history => history.ProviderKey = new("billing.history.v1")`.
* `FileChatHistoryProvider` writes a non-empty value for its declared `file-chat-history` state key into `session.StateBag`.

Without them, the agent entity rejects the turn (for a missing `ProviderKey`, the worker logs `DurableAgentHistoryBindingMismatchException`) and the caller's `RunAsync` keeps waiting instead of throwing. `03_After_OrchestratedTool` uses the same registration.

### 1. Run `01_Before_PlainMaf` (Plain MAF with `ChatHistoryProvider`)

Start the sample:

```powershell
dotnet run --project .\dotnet\01_Before_PlainMaf --no-build
```

What happens:
1. Turn 1 sends `"Hi, I'm cust-42. My outage ticket is INC-900."` and `FileChatHistoryProvider` saves the completed turn to `chat-history-sla-cust-42.json`.
2. Turn 2 sends `"Issue my $350 SLA credit now."` and invokes `IssueSlaCreditAsync`, which prints:
   `Contacting bank & waiting 8s to settle $350 credit for cust-42... (PRESS CTRL+C NOW!)`
3. Press `Ctrl+C` during that 8 second wait to kill the process.

Now resume the saved session:

```powershell
dotnet run --project .\dotnet\01_Before_PlainMaf --no-build -- --continue
```

What to expect:
* `FileChatHistoryProvider` loads the 2 messages from Turn 1, so the agent remembers `cust-42` and ticket `INC-900`.
* Turn 2 was lost when the process died. Nothing resumes the interrupted tool call, `gateway-ledger.log` is empty, and the agent reports that no `$350` credit was settled.
* Note on `RequirePerServiceCallChatHistoryPersistence = true` (`PerServiceCallChatHistoryPersistingChatClient`): Even if you enable per-service-call persistence so `ChatHistoryProvider` writes after every LLM call inside the function-calling loop, crashing while `IssueSlaCreditAsync` is in flight still loses the running tool execution and leaves a dangling `FunctionCallContent` in the saved transcript without a matching `FunctionResultContent`. On the next turn, OpenAI / Azure AI Foundry rejects the conversation with HTTP 400 (`An assistant message with 'tool_calls' must be followed by tool messages responding to each 'tool_call_id'`), whereas Durable Agents replay and complete the interrupted tool turn cleanly.

### 2. Run `02_After_DurableMaf` (Same Agent and Tool with `ConfigureDurableAgents`)

Run the exact same two steps against the durable version:

```powershell
dotnet run --project .\dotnet\02_After_DurableMaf --no-build
```

1. Wait for Turn 1 to complete and Turn 2 to print:
   `Contacting bank & waiting 8s to settle $350 credit for cust-42... (PRESS CTRL+C NOW!)`
2. Press `Ctrl+C` during the 8 second wait to kill the process.

Now run `--continue`:

```powershell
dotnet run --project .\dotnet\02_After_DurableMaf --no-build -- --continue
```

What to expect:
* As soon as the new worker process starts, DTS redelivers the uncommitted Turn 2 execution to the new process without the caller resending Turn 2.
* The new worker completes the 8 second bank settlement, writes `SETTLED $350 for cust-42` to `gateway-ledger.log`, and `FileChatHistoryProvider` persists the full `ChatMessage` objects (including the `"$type": "functionCall"` and `"$type": "functionResult"` entries) to `chat-history-sla-cust-42.json` (`6 messages total`).
* Turn 3 then runs (`8 messages total`) and the agent confirms both ticket `INC-900` (from Turn 1) and the settled `$350` SLA credit (from Turn 2).

### 3. Bonus: `03_After_OrchestratedTool` (Multi-Step Tool Checkpointing + Agent Session Wakeup)

If a tool has multiple distinct steps (Step 1: reserve credit in the gateway, Step 2: wait 8 seconds, Step 3: settle credit, Step 4: wake the original agent session back up when the background work finishes), `03_After_OrchestratedTool` shows how a tool can start an orchestration using `DurableAgentContext.Current.ScheduleNewOrchestration` and pass `DurableAgentContext.Current.CurrentSession.ToString()` so the orchestration can call `context.GetAgent("BillingAgent").RunAsync(..., session: callerSession)` when it completes:

```powershell
dotnet run --project .\dotnet\03_After_OrchestratedTool --no-build
```

When it prints `Activity 1 committed! Durable 8s timer started - PRESS CTRL+C NOW!`, press `Ctrl+C` and then run:

```powershell
dotnet run --project .\dotnet\03_After_OrchestratedTool --no-build -- --continue
```

What to expect:
* `ReserveCreditActivity` (Step 1) was already committed in DTS before the crash, so it is replayed from history and does not run a second time.
* On the new worker PID, the 8 second timer finishes, `SettleCreditActivity` (Step 3) settles the credit, and Step 4 calls `context.GetAgent("BillingAgent")` on the original session to record the completed settlement in `chat-history-sla-cust-42.json`.
* Turn 3 then runs on the same session and confirms both ticket `INC-900` and the settled `$350` credit, while `gateway-ledger.log` shows `RESERVED` on the first PID and `SETTLED` on the second PID.

---

## Part 2: Dynamic Fan-Out / Map-Reduce + Human-in-the-Loop Workflow (`04` vs. `05`)

Both `04_Before_PlainWorkflow` and `05_After_DurableWorkflow` build the exact same `IncidentAnalysis` workflow using `WorkflowBuilder` and inline `FunctionExecutor` lambdas:

1. `TriageIncident` parses `INC-900` and dynamically selects which branches to run using `AddFanOutEdge`.
2. Three branches run in parallel:
   * `LogsAnalyzer` (finishes in 1 second)
   * `MetricsAnalyzer` (finishes in 1 second)
   * `SecurityAuditor` (takes 8 seconds, giving you a window to press `Ctrl+C`)
3. `RootCauseSynthesizer` joins the outputs from all three branches using `AddFanInBarrierEdge` and produces a `RemediationProposal`.
4. `OnCallApproval` (`RequestPort.Create<RemediationProposal, RemediationDecision>("OnCallApproval")`) pauses the workflow for On-Call Engineer approval (a second place where you can press `Ctrl+C` while the workflow is waiting for human input).
5. `ExecuteRemediation` runs after approval and executes the remediation.

Every executor appends a line with its OS PID to `workflow-ledger.log` when it finishes.

### 1. Run `04_Before_PlainWorkflow` (Plain MAF Workflow with `CheckpointManager`)

Start the workflow:

```powershell
dotnet run --project .\dotnet\04_Before_PlainWorkflow --no-build
```

1. `TriageIncident` finishes Superstep 1 and saves a checkpoint to disk.
2. In Superstep 2, `LogsAnalyzer` and `MetricsAnalyzer` finish after 1 second and write to `workflow-ledger.log`, while `SecurityAuditor` prints:
   `Running 8s deep CVE & mTLS audit for INC-900... (PRESS CTRL+C NOW!)`
3. Press `Ctrl+C` while `SecurityAuditor` is running.

Now resume from the saved checkpoint:

```powershell
dotnet run --project .\dotnet\04_Before_PlainWorkflow --no-build -- --continue
```

What to expect:
* Plain MAF's `CheckpointManager` only saves checkpoints at the end of an entire superstep.
* Because `SecurityAuditor` crashed before Superstep 2 finished, the completed work from `LogsAnalyzer` and `MetricsAnalyzer` was not checkpointed.
* When `InProcessExecution.ResumeStreamingAsync` resumes from Superstep 1, both `LogsAnalyzer` and `MetricsAnalyzer` execute a second time before pausing at `OnCallApproval` and running `ExecuteRemediation` (you will see 8 total entries in `workflow-ledger.log`, with duplicate runs for `LogsAnalyzer` and `MetricsAnalyzer`).

### 2. Run `05_After_DurableWorkflow` (Same Workflow with `ConfigureDurableWorkflows`)

Start the durable workflow:

```powershell
dotnet run --project .\dotnet\05_After_DurableWorkflow --no-build
```

1. Wait for `LogsAnalyzer` and `MetricsAnalyzer` to complete (1 second), and press `Ctrl+C` while `SecurityAuditor` is in its 8 second scan (or wait until it pauses at `OnCallApproval` and press `Ctrl+C` there).
2. While the worker process is completely stopped (zero workers running), you can even send the human approval event directly to DTS:

```powershell
dotnet run --project .\dotnet\05_After_DurableWorkflow --no-build -- --approve
```

3. Now start a new worker process to resume the workflow:

```powershell
dotnet run --project .\dotnet\05_After_DurableWorkflow --no-build -- --continue
```

What to expect:
* With `ConfigureDurableWorkflows`, each parallel branch in the fan-out runs as its own Durable Task activity (`CallActivityAsync`), and `OnCallApproval` (`RequestPort`) waits on a durable external event (`WaitForExternalEvent`) at zero compute.
* When you run `--approve` while the worker is down, DTS durably buffers the `OnCallApproval` event in the orchestration mailbox (whereas running `dotnet run --project .\dotnet\04_Before_PlainWorkflow --no-build -- --approve` fails because Plain MAF has no external mailbox when the process is stopped).
* When the new worker starts with `--continue`, it skips `TriageIncident`, `LogsAnalyzer`, and `MetricsAnalyzer` (already committed before the crash), finishes `SecurityAuditor` and `RootCauseSynthesizer`, immediately consumes the buffered approval sent while the worker was stopped, and runs `ExecuteRemediation` (or if you did not run `--approve` first, it pauses at `OnCallApproval` and prompts you for Enter).
* `workflow-ledger.log` shows 6 total entries across the two worker PIDs, with zero duplicate executions (the `ExecuteRemediation` entry also names the PID that sent the offline approval).

---

## Python Samples

The `python/` folder contains the Python equivalents for Part 1 (`01_before_plain_maf.py` and `02_after_durable_maf.py`), using `FOUNDRY_PROJECT_ENDPOINT` and `FOUNDRY_MODEL`.

Install the GA `agent-framework-durabletask` `1.0.0` package and its dependencies (Python 3.11+):

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r .\python\requirements.txt
```

The durable sample writes durable agent state schema 2.0, which requires an explicit deployment mode. Set it once in the shell, and only for a task hub used by these samples alone (such as the local emulator):

```powershell
$env:DURABLE_AGENTS_DEPLOYMENT_MODE = "isolated_v2"
```

Without it, `DurableAIAgentWorker` fails at startup with `ValueError: Schema 2 requires an explicit deployment strategy...`.

Run the samples:

```powershell
# Before (Plain MAF with FileHistoryProvider):
python .\python\01_before_plain_maf.py
# Press Ctrl+C during Turn 2, then run:
python .\python\01_before_plain_maf.py --continue

# After (Durable MAF with DurableAIAgentWorker):
python .\python\02_after_durable_maf.py
# Press Ctrl+C during Turn 2, then run:
python .\python\02_after_durable_maf.py --continue
```

---

## License

[MIT](LICENSE). See [CONTRIBUTING.md](CONTRIBUTING.md), [SECURITY.md](SECURITY.md) and [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md).
