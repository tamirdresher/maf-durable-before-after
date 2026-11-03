# ============================================================================
# BEFORE: Plain Microsoft Agent Framework in Python (1 Agent, 1 Tool + HistoryProvider)
# ============================================================================
import asyncio
import json
import os
import signal
import sys
import time
from collections.abc import Sequence
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from agent_framework import Agent, AgentSession, HistoryProvider, Message, tool
from agent_framework.foundry import FoundryChatClient
from azure.identity.aio import AzureCliCredential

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


# --- Everything above this line is 100% IDENTICAL in 02_after_durable_maf.py! ---


async def main() -> None:
    agent = create_billing_agent()

    if "--continue" not in sys.argv:
        LEDGER.unlink(missing_ok=True)
        HISTORY_FILE.unlink(missing_ok=True)
        session = agent.create_session()
        SESSION_FILE.write_text(json.dumps(session.to_dict(), indent=2), encoding="utf-8")

        # Turn 1: Fast conversational turn - automatically saved by FileHistoryProvider!
        print('📨 [Turn 1] You: "Hi, I\'m cust-42. My outage ticket is INC-900."', flush=True)
        turn1 = await agent.run("Hi, I'm cust-42. My outage ticket is INC-900.", session=session)
        print(f"🤖 [Turn 1] BillingAgent: {turn1.text}", flush=True)

        # Turn 2: Long-running tool call - press Ctrl+C during the 8s wait!
        print('\n📨 [Turn 2] You: "Issue my $350 SLA credit now."', flush=True)
        turn2 = await agent.run("Issue my $350 SLA credit now.", session=session)
        print(f"🤖 [Turn 2] BillingAgent: {turn2.text}", flush=True)
    else:
        # Restarted after crash: FileHistoryProvider loads chat-history-sla-cust-42.json automatically!
        session = AgentSession.from_dict(json.loads(SESSION_FILE.read_text(encoding="utf-8")))
        print('\n📨 [Turn 3] You: "What is my outage ticket, and was my $350 SLA credit settled?"', flush=True)
        turn3 = await agent.run("What is my outage ticket, and was my $350 SLA credit settled?", session=session)
        print(f"\n🤖 [Turn 3] BillingAgent: {turn3.text}", flush=True)


if __name__ == "__main__":
    asyncio.run(main())
