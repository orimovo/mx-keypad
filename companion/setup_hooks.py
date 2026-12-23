"""Preview or merge only MX companion hooks into the current user's settings."""
import argparse
import json
import os
from pathlib import Path
import runpy
import shlex
import sys
import tempfile
import uuid

SCRIPT = Path(__file__).resolve().with_name('hooks.py')
EVENTS = runpy.run_path(str(SCRIPT))['EVENTS']


def handler(provider):
    exe = sys.executable
    args = ['-IB', str(SCRIPT), provider]
    if provider == 'Claude':
        return dict(type='command', command=exe, args=args, timeout=2, onFailure='continue')
    if os.name == 'nt':
        if any(ch in exe + str(SCRIPT) for ch in '%!$\x60"\n\r'):
            raise ValueError('Use a Windows installation path without shell substitution characters')
        # Codex's default Windows command runner uses COMSPEC /C. Quote even
        # paths without spaces, which can still contain shell operators.
        command = f'"{exe}" -IB "{SCRIPT}" {provider}'
    else:
        command = shlex.join([exe, *args])
    return dict(type='command', command=command, timeout=2)


def unique_object(items):
    data = dict(items)
    if len(data) != len(items):
        raise ValueError('Duplicate JSON keys in settings, no changes made')
    return data


def update(provider, before, remove):
    data = json.loads(before if before is not None else b'{}', object_pairs_hook=unique_object)
    if not isinstance(data, dict) or not isinstance(data.get('hooks', {}), dict):
        raise ValueError('Unrecognized settings for ' + provider)
    hooks = data.get('hooks', {})
    changed = False
    for event in EVENTS[provider]:
        groups = hooks.get(event, [])
        if not isinstance(groups, list):
            raise ValueError('Unrecognized hook group for ' + event)
        ours = {'hooks': [handler(provider)]}
        if event == 'Notification':
            ours['matcher'] = '^permission_prompt$'
        if remove and ours in groups:
            groups.remove(ours)
            if not groups:
                del hooks[event]
            changed = True
        elif not remove and ours not in groups:
            hooks[event] = groups + [ours]
            changed = True
    if not changed:
        return before
    if hooks:
        data['hooks'] = hooks
    else:
        data.pop('hooks', None)
    return (json.dumps(data, indent=2, ensure_ascii=False, allow_nan=False) + '\n').encode()


def read(path):
    if path.is_symlink():
        raise ValueError('Refusing to replace settings symlink ' + str(path))
    return path.read_bytes() if path.exists() else None


def replace(path, before, after):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as stream:
        staged = Path(stream.name)
        if after is not None:
            stream.write(after)
            stream.flush()
            os.fsync(stream.fileno())
    try:
        if read(path) != before:
            raise ValueError('Settings changed concurrently: ' + str(path))
        if after is None:
            path.unlink()
        else:
            os.replace(staged, path)
    finally:
        staged.unlink(missing_ok=True)


def configure(paths, apply=False, remove=False):
    changes = []
    for provider, path in paths.items():
        before = read(path)
        after = update(provider, before, remove)
        if before != after:
            changes.append((path, before, after))
        print(provider, path, 'unchanged' if before == after else ('remove' if remove else 'add'))
    if not apply:
        print('Preview only. Use --apply to write and back up existing files.')
        return
    done = []
    try:
        for path, before, after in changes:
            path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
            if before is not None:
                backup = path.with_name(path.name + '.mx-' + uuid.uuid4().hex + '.bak')
                replace(backup, None, before)
                print('Backup:', backup)
            replace(path, before, after)
            done.append((path, before, after))
    except BaseException:
        for path, before, after in reversed(done):
            if read(path) == after:
                replace(path, after, before)
        raise
    if not remove and 'Codex' in paths:
        print('Review new hooks in Codex /hooks or Settings > Hooks. Trust is unchanged.')


if __name__ == '__main__':
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--apply', action='store_true')
    parser.add_argument('--remove', action='store_true')
    parser.add_argument('--provider', choices=list(EVENTS))
    args = parser.parse_args()
    home = Path.home()
    paths = {'Codex': Path(os.environ.get('CODEX_HOME') or home/'.codex')/'hooks.json',
             'Claude': Path(os.environ.get('CLAUDE_CONFIG_DIR') or home/'.claude')/'settings.json'}
    try:
        configure({args.provider:paths[args.provider]} if args.provider else paths, args.apply, args.remove)
    except (OSError, ValueError) as exc:
        sys.exit('MX hooks: ' + str(exc))
