"""Local quota snapshots only. TSV: window, remaining %, reset (0 unknown), observed."""
import datetime
import os
import json
import math
import re
import sqlite3
import sys
import time
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parent))
import mx_win


def number(value):
    return type(value) in (float, int) and math.isfinite(value)


def reading(minutes, used, reset, observed, now):
    if type(minutes) is not int or not 0 < minutes <= 525600:
        return None
    if not number(used) or not 0 <= used <= 100:
        return None
    if not number(observed) or not now - minutes * 60 < observed <= now + 60:
        return None
    if reset is None:
        reset = 0
    elif not number(reset) or not now < reset <= observed + minutes * 60 + 300:
        return None
    if minutes % 1440 == 0:
        label = str(minutes // 1440) + 'd'
    elif minutes % 60 == 0:
        label = str(minutes // 60) + 'h'
    else:
        label = str(minutes) + 'm'
    return label, math.floor(100 - used), int(reset), int(observed)


def load_json(path):
    try:
        if path.is_symlink() or not path.is_file():
            return {}, 0
        with path.open('rb') as f:
            data = json.loads(f.read(1024 * 1024))
            return (data if isinstance(data, dict) else {}), int(os.fstat(f.fileno()).st_mtime)
    except (ValueError, OSError):
        return {}, 0


def claude(home, now):
    cache, stamp = load_json(mx_win.cache(home) / 'claude-limits.json')
    limits = cache.get('rate_limits')
    desktop, _ = load_json(mx_win.desktop(home) / 'plan-usage-history.json')
    samples = desktop.get('samples')
    # Keep a single snapshot. Never combine different organisations' readings.
    history = max((s for s in samples if isinstance(s, dict) and number(s.get('t'))),
                  key=lambda s: s['t'], default={}) if isinstance(samples, list) else {}
    recorded = history.get('t', 0) // 1000
    values = history.get('u', history)  # Desktop v2 wraps utilization, v1 does not.
    prefer_cli = isinstance(limits, dict) and bool(limits) and stamp >= recorded
    for key, short, minutes in [('five_hour', 'fh', 300), ('seven_day', 'sd', 10080)]:
        if prefer_cli:
            entry = limits.get(key)
            if not isinstance(entry, dict):
                continue
            row = reading(minutes, entry.get('used_percentage'), entry.get('resets_at'), stamp, now)
        elif isinstance(values, dict):
            # Desktop records historical utilization only. Never infer reset times.
            row = reading(minutes, values.get(short), None, recorded, now)
        else:
            continue
        if row:
            yield row


# Only deserialize quota telemetry, never a message or tool argument. Match the
# actual envelope so a pasted log or command output cannot spoof a usage update.
COUNT = re.compile(rb'^\{"timestamp":"[^"]+",(?:"ordinal":\d+,)?"type":"event_msg","payload":\{"type":"token_count",')


def codex_sample(path):
    with path.open('rb') as stream:
        stream.seek(max(0, path.stat().st_size - 512 * 1024))
        lines = stream.read(512 * 1024).splitlines()
    for line in reversed(lines):
        match = COUNT.match(line)
        if not match or len(line) > 65536:
            continue
        try:
            event = json.loads(line)
            limits = event['payload'].get('rate_limits')
            if not isinstance(limits, dict) or limits.get('limit_id') not in ('codex', None):
                continue
            if not any(isinstance(limits.get(key), dict) for key in ('primary', 'secondary')):
                continue
            observed = datetime.datetime.fromisoformat(event['timestamp'].replace('Z', '+00:00'))
            return int(observed.timestamp()), limits
        except (ValueError, TypeError, KeyError, OverflowError, AttributeError):
            continue


def codex(home, now):
    root = mx_win.codex(home)
    sessions = (root / 'sessions').resolve()
    with sqlite3.connect((root / 'state_5.sqlite').as_uri()+'?mode=ro', uri=True, timeout=.2) as db:
        paths = db.execute('''SELECT rollout_path FROM threads WHERE archived=0 AND updated_at>?
                              ORDER BY updated_at DESC LIMIT 16''', (now - 7*86400,)).fetchall()
    latest = (0, {})
    for (raw,) in paths:
        try:
            path = Path(mx_win.drive(raw))
            if not mx_win.local(path) or path.suffix != '.jsonl' or path.is_symlink() or sessions not in path.resolve().parents:
                continue
            if not path.is_file() or path.stat().st_mtime < latest[0]:
                continue
            sample = codex_sample(path)
            if sample and latest[0] < sample[0] <= now + 60:
                latest = sample
        except (OSError, TypeError, ValueError):
            continue
    observed, limits = latest
    for key in ('primary', 'secondary'):
        entry = limits.get(key)
        if not isinstance(entry, dict):
            continue
        row = reading(entry.get('window_minutes'), entry.get('used_percent'),
                      entry.get('resets_at'), observed, now)
        if row:
            yield row


def read(provider, home=Path.home(), now=None):
    get = {'Claude': claude, 'Codex': codex}.get(provider)
    if not get:
        return []
    try:
        return list(get(home, int(time.time()) if now is None else now))
    except (OSError, ValueError, TypeError, OverflowError, sqlite3.Error):
        return []


if __name__ == '__main__':
    if len(sys.argv) != 2:
        sys.exit(2)
    for row in read(sys.argv[1]):
        print(*row, sep='\t')
