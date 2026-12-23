"""Quiet, local Codex/Claude Code status hook. Never retain a hook payload."""
import json
import os
from pathlib import Path
import re
import sys
import tempfile
import time
import uuid

COMMON = {
    'SessionStart': 'Idle', 'SessionEnd': 'End', 'UserPromptSubmit': 'Running',
    'PermissionRequest': 'Input', 'PostToolUse': 'Running',
    'SubagentStart': 'Running', 'SubagentStop': 'End', 'Stop': 'Idle', 'Interrupt': 'Idle',
}
EVENTS = {
    'Codex': COMMON,
    'Claude': dict(COMMON, StopFailure='Idle', PostToolUseFailure='Running', Notification='Input'),
}


def status_event(provider, payload):
    if not isinstance(payload, dict) or provider not in EVENTS:
        return
    kind = payload.get('hook_event_name')
    state = EVENTS[provider].get(kind) if isinstance(kind, str) else None
    session = payload.get('session_id')
    if not state or not isinstance(session, str):
        return
    if kind == 'Notification' and payload.get('notification_type') != 'permission_prompt':
        return
    try:
        session = str(uuid.UUID(session))
    except ValueError:
        if provider != 'Codex' or not re.fullmatch(r'thr_[A-Za-z0-9_-]{1,80}', session):
            return
    event = dict(provider=provider, id=session, status=state, time=time.time())
    agent = payload.get('agent_id')
    if kind.startswith('Subagent') or agent:
        if not isinstance(agent, str) or not re.fullmatch('[A-Za-z0-9_-]{1,80}', agent):
            return
        if provider == 'Claude':
            # The existing MX Agents sessions reader uses this exact mapping.
            agent = str(uuid.uuid5(uuid.UUID(session), agent))
        if agent != session:
            event.update(parent=session, id=agent)
    return event


def emit(event):
    home = Path(os.environ.get('MX_HOME') or Path.home() / '.mx-keypad')
    inbox = home / 'inbox'
    if not home.is_absolute() or home.is_symlink() or inbox.is_symlink():
        return
    home.mkdir(mode=0o700, parents=True, exist_ok=True)
    inbox.mkdir(mode=0o700, exist_ok=True)
    # Do not fill the drive if the service has been stopped.
    with os.scandir(inbox) as entries:
        for n, _ in enumerate(entries):
            if n >= 1024:
                return
    with tempfile.NamedTemporaryFile(mode='w', dir=inbox, delete=False) as stream:
        tmp = Path(stream.name)
        json.dump(event, stream)
    try:
        os.replace(tmp, inbox / (uuid.uuid4().hex + '.json'))
    finally:
        tmp.unlink(missing_ok=True)


def main():
    os.umask(0o077)
    # Bound memory even on large tool outputs. Never print raw input or hook output.
    limit = 4 * 1024 * 1024
    raw = sys.stdin.buffer.read(limit + 1)
    if len(raw) <= limit and len(sys.argv) == 2:
        event = status_event(sys.argv[1], json.loads(raw))
        if event:
            emit(event)


if __name__ == '__main__':
    try:
        main()
    except (OSError, ValueError, RecursionError, TypeError):
        pass  # Observability must never block an agent turn or decide approval.
