"""Bundle the standalone bridge for this machine's ChatGPT desktop marketplace."""
import json
from pathlib import Path
import shutil
import sys

def build():
    root = Path(__file__).resolve().parent
    plugin = root / 'marketplace' / 'plugins' / 'mx-keypad'
    shutil.copyfile(root / 'mcp_bridge.py', plugin / 'mcp_bridge.py')
    config = {
        'mcpServers': {
            'mx_keypad': dict(command=sys.executable,
                              args=['-IB', 'mcp_bridge.py', 'ChatGPT'],
                              cwd='.')
        }
    }
    (plugin / '.mcp.json').write_text(json.dumps(config, indent=2) + '\n', encoding='utf-8')

if __name__ == '__main__':
    build()
