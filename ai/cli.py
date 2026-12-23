"""Read the selected CLI's local session metadata. No fallback to the newest chat."""
import ctypes
import json
import os
import re
import sqlite3
import subprocess
import sys
import time
from contextlib import closing
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE if (HERE / 'sessions.py').exists() else
                       HERE.parent / ('windows/Agents' if os.name == 'nt' else 'MXAgents')))
import sessions


def process(pid):
    if os.name == 'nt':
        from ctypes import wintypes as w
        kernel = ctypes.WinDLL('kernel32')
        kernel.OpenProcess.restype = w.HANDLE
        handle = w.HANDLE(kernel.OpenProcess(0x1000, False, pid))
        if not handle:
            raise OSError
        try:
            name = ctypes.create_unicode_buffer(32768)
            size = w.DWORD(len(name))
            times = [w.FILETIME() for _ in range(4)]
            if not kernel.QueryFullProcessImageNameW(handle, 0, name, ctypes.byref(size)):
                raise OSError
            if not kernel.GetProcessTimes(handle, *(ctypes.byref(t) for t in times)):
                raise OSError
            start = times[0].dwHighDateTime << 32 | times[0].dwLowDateTime
            return Path(name.value).stem.lower(), int(start / 10000000 - 11644473600)
        finally:
            kernel.CloseHandle(handle)
    line = subprocess.check_output(['/bin/ps', '-p', str(pid), '-o', 'lstart=,comm='],
                                   text=True, timeout=1, env={'LC_ALL': 'C'})
    *stamp, name = line.strip().split(None, 5)
    return Path(name).name.lower(), int(time.mktime(time.strptime(' '.join(stamp))))


def windows_open(pid, paths):
    """Query Restart Manager for file owners. Never request restart or shutdown."""
    from ctypes import wintypes as w

    class Owner(ctypes.Structure):
        _fields_ = [('pid', w.DWORD), ('start', w.FILETIME), ('app', w.WCHAR * 256),
                    ('service', w.WCHAR * 64), ('kind', w.DWORD), ('status', w.DWORD),
                    ('session', w.DWORD), ('restartable', w.BOOL)]

    manager = ctypes.WinDLL('rstrtmgr')
    key = ctypes.create_unicode_buffer(33)
    handle = w.DWORD()
    if manager.RmStartSession(ctypes.byref(handle), 0, key):
        raise OSError
    try:
        files = (w.LPCWSTR * len(paths))(*map(str, paths))
        if manager.RmRegisterResources(handle, len(files), files, 0, None, 0, None):
            raise OSError
        owners = (Owner * 128)()
        needed, count, reason = w.UINT(), w.UINT(len(owners)), w.DWORD()
        if manager.RmGetList(handle, ctypes.byref(needed), ctypes.byref(count),
                             owners, ctypes.byref(reason)):
            raise OSError
        return any(owner.pid == pid for owner in owners[:count.value])
    finally:
        manager.RmEndSession(handle)


def owned_locks(pid, paths):
    if not paths:
        return []
    if os.name == 'nt':
        # Test groups to avoid one Restart Manager session per stale lock.
        def matching(group):
            if not windows_open(pid, group):
                return []
            if len(group) == 1:
                return group
            middle = len(group) // 2
            return matching(group[:middle]) + matching(group[middle:])
        return matching(paths)
    output = subprocess.check_output(['/usr/sbin/lsof', '-nP', '-a', '-p', str(pid), '-Fn'],
                                     text=True, timeout=1, errors='replace')
    names = {line[1:] for line in output.splitlines() if line.startswith('n')}
    return [path for path in paths if str(path) in names]


def database(path):
    return closing(sqlite3.connect(path.as_uri() + '?mode=ro', uri=True, timeout=.15))


def codex(root, pid):
    with database(root / 'state_5.sqlite') as db:
        data = db.execute("select id,rollout_path,model,reasoning_effort from threads "
                          "where source='cli' and archived=0")
        rows = {key: (path, model, effort) for key, path, model, effort in data
                if re.fullmatch(sessions.UUID, key)}
    locks = [root / 'thread-writer-locks' / (key + '.lock') for key in rows]
    matches = owned_locks(pid, [p for p in locks if not p.is_symlink() and p.is_file()])
    if len(matches) != 1:
        return None
    key = matches[0].stem
    path, model, effort = rows[key]
    turn = offset = None
    try:
        with database(root / 'thread_history_1.sqlite') as db:
            turn, offset = db.execute(
                'select turn_id, rollout_byte_offset from thread_turns where thread_id=? '
                'order by rollout_ordinal desc limit 1', (key,)).fetchone() or (None, None)
    except sqlite3.Error:
        pass
    model, mode, effort = sessions.codex_settings(root, path, turn, offset, model, effort)
    return model, effort, str(sessions.codex_context(root, path)), mode, key


def claude(home, root, pid, birth):
    path = root / 'sessions' / f'{pid}.json'
    if path.is_symlink() or not path.is_file() or path.stat().st_size > 65536:
        return None
    data = json.loads(path.read_text(encoding='utf-8'))
    key = data['sessionId']
    start = sessions.started(data.get('startedAt'))
    if (data['pid'] != pid or not re.fullmatch(sessions.UUID, key)
            or data.get('hostSessionId') or data.get('entrypoint') != 'cli'
            or data.get('kind', 'interactive') != 'interactive' or start < birth):
        return None
    if os.name != 'nt' and data.get('procStart'):
        if int(time.mktime(time.strptime(data['procStart']))) != birth:
            return None
    context, model, mode, effort = sessions.claude_context(home, key, start)
    return model, effort, context, mode, key


def read(provider, pid, home=Path.home()):
    if not 1 < pid <= 2147483647 or provider not in ('Codex', 'Claude'):
        return None
    name, birth = process(pid)
    if not re.fullmatch(provider.lower() + r'(?:-(?:aarch64|x86_64)-apple-darwin)?', name):
        return None
    variable = 'CODEX_HOME' if provider == 'Codex' else 'CLAUDE_CONFIG_DIR'
    root = Path(os.getenv(variable) or home / ('.' + provider.lower()))
    if not root.is_absolute() or (os.name == 'nt' and not sessions.mx_win.local(root)):
        return None
    row = (codex(root.resolve(), pid) if provider == 'Codex'
           else claude(home, root, pid, birth))
    return row if row and process(pid) == (name, birth) else None


if __name__ == '__main__':
    if len(sys.argv) != 4 or sys.argv[1] != '--read':
        sys.exit(2)
    try:
        result = read(sys.argv[2], int(sys.argv[3]))
        if result:
            print('\t'.join(result))
    except (OSError, ValueError, OverflowError, TypeError, KeyError, sqlite3.Error,
            subprocess.SubprocessError):
        pass
