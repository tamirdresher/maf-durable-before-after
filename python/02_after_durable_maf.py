# ============================================================================
# AFTER: MAF + Durable Extension in Python (100% Same Agent, Tool & HistoryProvider)
# ============================================================================
import json
import os
import signal
import sys
import time
from collections.abc import Sequence
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from agent_framework import Agent, HistoryProvider, Message, tool
from agent_framework.foundry import FoundryChatClient
from agent_framework_durabletask import DurableAgentSession, DurableAIAgentClient, DurableAIAgentWorker
from azure.identity import AzureCliCredential as SyncAzureCliCredential
from azure.identity.aio import AzureCliCredential
from durabletask.azuremanaged.client import DurableTaskSchedulerClient
from durabletask.azuremanaged.worker import DurableTaskSchedulerWorker

signal.signal(signal.SIGINT, lambda *_: (print(f"\n💥 [PID {os.getpid()}] Process hard-killed (Ctrl+C) mid-execution!", flush=True), os._exit(130)))

ROOT_DIR = Path(__file__).resolve().parent.parent
LEDGER = ROOT_DIR / "gateway-ledger.log"
HISTORY_FILE = ROOT_DIR / "chat-history-sla-cust-42.json"
SESSION_FILE = ROOT_DIR / "session-sla-cust-42.json"


class FileHistoryProvider(HistoryProvider):
    """Standard MAF HistoryProvider that persists conversation messages to a JSON file on disk."""

    def __init__(self, path: Path) -> None:
        super().__init__("file_history")
        self._path = path

    async def get_messages(self, session_id: str | None, *, state: dict[str, Any] | None = None, **kwargs: Any) -> list[Message]:
        if not self._path.exists():
            return []
        entries = json.loads(self._path.read_text(encoding="utf-8"))
        print(f"  📂 [HistoryProvider] Loaded {len(entries)} messages from {self._path.name}", flush=True)
        return [Message.from_json(e) for e in entries]

    async def save_messages(self, session_id: str | None, messages: Sequence[Message], *, state: dict[str, Any] | None = None, **kwargs: Any) -> None:
        if not messages:
            return
        entries = json.loads(self._path.read_text(encoding="utf-8")) if self._path.exists() else []
        entries.extend(m.to_json() for m in messages)
        self._path.write_text(json.dumps(entries, indent=2), encoding="utf-8")
        print(f"  💾 [HistoryProvider] Saved transcript to {self._path.name} ({len(entries)} messages total)", flush=True)


@tool
def issue_sla_credit(customer_id: str, amount: float) -> str:
    """Issue an SLA outage credit to a customer account and wait for bank settlement."""
    pid = os.getpid()
    print(
        f"  ⏳ [PID {pid}] Contacting bank & waiting 8s to settle ${amount:.2f} credit for {customer_id}... (PRESS CTRL+C NOW!)",
        flush=True,
    )
    time.sleep(8)

    now_done = datetime.now(timezone.utc).strftime("%H:%M:%S")
    settle_entry = f"[{now_done}] pid={pid} SETTLED ${amount:.2f} for {customer_id}"
    with LEDGER.open("a", encoding="utf-8") as f:
        f.write(settle_entry + "\n")
    print(f"  ✅ {settle_entry}", flush=True)
    return f"SLA credit of ${amount:.2f} settled for {customer_id} (workerPid: {pid})."


def create_billing_agent() -> Agent:
    return Agent(
        client=FoundryChatClient(
            project_endpoint=os.environ["FOUNDRY_PROJECT_ENDPOINT"],
            model=os.environ["FOUNDRY_MODEL"],
            credential=AzureCliCredential(),
        ),
        name="BillingAgent",
        instructions="You are a billing support agent. Use issue_sla_credit to issue requested SLA credits.",
        tools=[issue_sla_credit],
        default_options={"store": False},
        context_providers=[FileHistoryProvider(HISTORY_FILE)],
    )


# --- Everything above this line is 100% IDENTICAL to 01_before_plain_maf.py! ---


def main() -> None:
    conn_str = os.getenv("DURABLE_TASK_SCHEDULER_CONNECTION_STRING", "")
    conn_parts = dict(p.split("=", 1) for p in conn_str.split(";") if "=" in p)
    endpoint = conn_parts.get("Endpoint") or os.getenv("ENDPOINT", "http://localhost:8080")
    taskhub = conn_parts.get("TaskHub") or os.getenv("TASKHUB", "default")
    is_cloud = not any(h in endpoint.lower() for h in ("localhost", "127.0.0.1"))
    credential = SyncAzureCliCredential() if is_cloud else None
    print(f"[DTS: {endpoint} | TaskHub={taskhub}]", flush=True)

    dts_worker = DurableTaskSchedulerWorker(
        host_address=endpoint, secure_channel=is_cloud, taskhub=taskhub, token_credential=credential
    )
    DurableAIAgentWorker(dts_worker).add_agent(create_billing_agent())
    dts_worker.start()

    dts_client = DurableTaskSchedulerClient(
        host_address=endpoint, secure_channel=is_cloud, taskhub=taskhub, token_credential=credential
    )
    agent = DurableAIAgentClient(dts_client, max_poll_retries=60, poll_interval_seconds=1.0).get_agent("BillingAgent")

    try:
        if "--continue" not in sys.argv:
            LEDGER.unlink(missing_ok=True)
            HISTORY_FILE.unlink(missing_ok=True)
            session = agent.create_session()
            SESSION_FILE.write_text(json.dumps(session.to_dict(), indent=2), encoding="utf-8")

            # Turn 1: Fast conversational turn - automatically saved by FileHistoryProvider!
            print('📨 [Turn 1] You: "Hi, I\'m cust-42. My outage ticket is INC-900."', flush=True)
            turn1 = agent.run("Hi, I'm cust-42. My outage ticket is INC-900.", session=session)
            print(f"🤖 [Turn 1] BillingAgent: {turn1.text}", flush=True)

            # Turn 2: Long-running tool call - press Ctrl+C during the 8s wait!
            print('\n📨 [Turn 2] You: "Issue my $350 SLA credit now."', flush=True)
            turn2 = agent.run("Issue my $350 SLA credit now.", session=session)
            print(f"🤖 [Turn 2] BillingAgent: {turn2.text}", flush=True)
        else:
            # Restarted after crash: FileHistoryProvider loads chat-history-sla-cust-42.json automatically!
            session = DurableAgentSession.from_dict(json.loads(SESSION_FILE.read_text(encoding="utf-8")))
            print('\n📨 [Turn 3] You: "What is my outage ticket, and was my $350 SLA credit settled?"', flush=True)
            turn3 = agent.run("What is my outage ticket, and was my $350 SLA credit settled?", session=session)
            print(f"\n🤖 [Turn 3] BillingAgent: {turn3.text}", flush=True)
    finally:
        dts_worker.stop()


if __name__ == "__main__":
    main()
