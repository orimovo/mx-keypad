"""Configure the local MX Agents workspace and GitHub Actions keys."""
import argparse
import os
from pathlib import Path
import re
import struct
import tempfile
import zlib

OWNER = r'[A-Za-z0-9][A-Za-z0-9-]{0,38}'
PART = r'[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}'
WORKFLOW = '/'.join([OWNER, PART, PART]) + r'\.ya?ml'


def read_slots(path, count):
    if path.is_symlink():
        raise ValueError(f'Refusing linked file {path}')
    rows = path.read_text(encoding='utf-8-sig').splitlines() if path.exists() else []
    if len(rows) > count:
        raise ValueError(f'Check {path} for extra rows before editing')
    return rows + [''] * (count - len(rows))


def write(path, data):
    if path.is_symlink():
        raise ValueError(f'Refusing linked file {path}')
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as tmp:
        staged = Path(tmp.name)
        tmp.write(data)
    try:
        os.replace(staged, path)
    finally:
        staged.unlink(missing_ok=True)


def png(path):
    with path.open('rb') as f:
        data = f.read(1024 * 1024 + 1)
    if len(data) > 1024 * 1024 or not data.startswith(b'\x89PNG\r\n\x1a\n\0\0\0\rIHDR'):
        raise ValueError('Choose a PNG up to 1 MiB')
    if len(data) < 33 or not all(1 <= x <= 1024 for x in struct.unpack('>II', data[16:24])):
        raise ValueError('Choose a PNG up to 1024 by 1024 pixels')
    pos = 8
    pixels = False
    while pos + 12 <= len(data):
        size, kind = struct.unpack_from('>I4s', data, pos)
        end = pos + 8 + size
        if end + 4 > len(data) or zlib.crc32(data[pos+4:end]) != int.from_bytes(data[end:end+4], 'big'):
            break
        pos = end + 4
        pixels |= kind == b'IDAT' and size > 0
        if kind == b'IEND':
            if pixels and size == 0 and pos == len(data):
                return data
            break
    raise ValueError('Incomplete or corrupt PNG')


def configure(root, args):
    if root.is_symlink():
        raise ValueError('Refusing linked settings directory')
    flows = args.command in ('workflow', 'clear-workflow')
    file = root / ('workflows.txt' if flows else 'owners.txt')
    rows = read_slots(file, 9 if flows else 2)
    if args.command == 'list':
        for i, row in enumerate(rows, 1):
            owner, _, name = row.partition('\t')
            icon = ' [icon]' if (root / f'workspace{i}.png').is_file() else ''
            print(f'Workspace {i}  {name or owner or "(empty)"} {owner if name else ""}{icon}')
        for i, row in enumerate(read_slots(root / 'workflows.txt', 9), 1):
            print(f'CI {i}  {row or "(empty)"}')
        return

    index = args.slot - 1
    entry = ''
    remove_icon = args.command == 'clear'
    image = None
    icon = root / f'workspace{args.slot}.png'
    if args.command == 'set':
        if not re.fullmatch(OWNER, args.owner):
            raise ValueError('Expected a GitHub user or organization name')
        for i, row in enumerate(rows):
            if i != index and row.partition('\t')[0].lower() == args.owner.lower():
                raise ValueError(f'Owner already assigned to workspace {i+1}')
        old, _, label = rows[index].partition('\t')
        changed = old.lower() != args.owner.lower()
        name = args.name.strip() if args.name is not None else ('' if changed else label)
        if not name.isprintable() or len(name.encode('utf-16-le')) > 64:
            raise ValueError('Use a display name of up to 32 printable characters')
        entry = args.owner + ('\t' + name if name else '')
        image = png(args.icon) if args.icon else None
        remove_icon = changed or args.no_icon
    elif args.command == 'workflow':
        entry = args.path
        if not re.fullmatch(WORKFLOW, entry):
            raise ValueError('Use owner/repo/workflow.yml or owner/repo/workflow.yaml')

    rows[index] = entry
    root.mkdir(mode=0o700, exist_ok=True)
    if image:
        write(icon, image)
    elif remove_icon:
        icon.unlink(missing_ok=True)
    write(file, ('\n'.join(rows) + '\n').encode())
    print(f'Saved {file.name} slot {args.slot}. Reload MX Agents to apply.')


def main(argv=None, root=None):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='command', required=True)
    commands.add_parser('list', help='Show local assignments')
    add = commands.add_parser('set', help='Set a workspace')
    add.add_argument('slot', type=int, choices=(1, 2))
    add.add_argument('owner', help='GitHub user or organization')
    add.add_argument('--name', help='Display name')
    icons = add.add_mutually_exclusive_group()
    icons.add_argument('--icon', type=Path, help='Local PNG to copy')
    icons.add_argument('--no-icon', action='store_true', help='Remove the custom icon')
    commands.add_parser('clear', help='Clear a workspace').add_argument('slot', type=int, choices=(1, 2))
    workflow = commands.add_parser('workflow', help='Assign a CI key')
    workflow.add_argument('slot', type=int, choices=range(1, 10))
    workflow.add_argument('path', help='owner/repository/workflow.yml')
    commands.add_parser('clear-workflow', help='Clear a CI key').add_argument('slot', type=int, choices=range(1, 10))
    try:
        configure(root or Path.home() / '.mx-keypad', parser.parse_args(argv))
    except (OSError, ValueError) as exc:
        parser.error(str(exc))


if __name__ == '__main__':
    main()
