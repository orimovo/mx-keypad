"""Local, newline-delimited MCP stdio bridge for the MX companion. Python 3.9+."""
import argparse
import json
import os
from pathlib import Path
import sys
import tempfile
import time
import uuid

PROVIDERS = ('ChatGPT', 'Claude', 'Codex')
STATUSES = ('Running', 'Input', 'Idle')
VERSIONS = ('2025-11-25', '2025-06-18', '2025-03-26', '2024-11-05')
MAX_LINE = 256 * 1024
TOOLS = [
    dict(name='mx_health', description='Check whether the local keypad companion and Superwhisper are available.',
         inputSchema=dict(type='object', properties={}, additionalProperties=False),
         annotations=dict(readOnlyHint=True, openWorldHint=False)),
    dict(name='mx_signal', description='Only on explicit user request, signal this app’s status to the local MX keypad.',
         inputSchema=dict(type='object', properties=dict(status=dict(type='string', enum=list(STATUSES))),
                          required=['status'], additionalProperties=False),
         annotations=dict(readOnlyHint=False, destructiveHint=False, openWorldHint=False)),
]


def health(home):
    offline = dict(ready=False, superwhisper=False)
    path = home / 'health.json'
    try:
        if home.is_symlink() or path.is_symlink() or not path.is_file():
            return offline
        with path.open('rb') as f:
            data = json.loads(f.read(8192))
        if data['ready'] is True and -2 <= time.time() - data['time'] <= 30:
            return dict(ready=True, superwhisper=data.get('superwhisper') is True)
    except (OSError, ValueError, KeyError, TypeError, OverflowError, RecursionError):
        pass
    return offline


def signal(home, provider, status):
    if provider not in PROVIDERS or status not in STATUSES:
        raise ValueError('Unsupported signal')
    inbox = home / 'inbox'
    if home.is_symlink() or inbox.is_symlink():
        raise OSError('Invalid inbox')
    inbox.mkdir(mode=0o700, parents=True, exist_ok=True)
    event = dict(provider=provider, id='desktop', status=status, time=time.time())
    with tempfile.NamedTemporaryFile(dir=inbox, delete=False) as f:
        temp = Path(f.name)
        try:
            f.write(json.dumps(event).encode('utf-8'))
            f.close()
            os.replace(temp, inbox / (uuid.uuid4().hex + '.json'))
        finally:
            temp.unlink(missing_ok=True)


def tool_result(data, failed=False):
    return dict(content=[dict(type='text', text=json.dumps(data))], isError=failed)


class Bridge:
    def __init__(self, home, provider):
        self.home = home
        self.provider = provider
        self.initialized = False

    def handle(self, msg):
        def error(code, message):
            return dict(jsonrpc='2.0', id=request_id, error=dict(code=code, message=message))

        request_id = None
        if not isinstance(msg, dict) or msg.get('jsonrpc') != '2.0' or not isinstance(msg.get('method'), str):
            return error(-32600, 'Invalid request')
        if 'id' not in msg:
            return None  # Notifications never perform actions or receive a response.
        if type(msg['id']) not in (int, str):
            return error(-32600, 'Invalid request id')
        request_id = msg['id']
        method, params = msg['method'], msg.get('params', {})
        if not isinstance(params, dict):
            return error(-32602, 'Expected named parameters')
        if method == 'initialize':
            version = params.get('protocolVersion')
            result = dict(protocolVersion=version if version in VERSIONS else VERSIONS[0],
                          capabilities=dict(tools=dict(listChanged=False)),
                          serverInfo=dict(name='mx-keypad', version='1.0.1'))
            self.initialized = True
        elif method == 'ping':
            result = {}
        elif not self.initialized:
            return error(-32002, 'Initialize first')
        elif method == 'tools/list':
            result = dict(tools=TOOLS)
        elif method == 'tools/call':
            name, args = params.get('name'), params.get('arguments', {})
            if not isinstance(args, dict):
                return error(-32602, 'Invalid tool arguments')
            if name == 'mx_health' and not args:
                result = tool_result(health(self.home))
            elif name == 'mx_signal' and set(args) == {'status'} and args['status'] in STATUSES:
                if not health(self.home)['ready']:
                    result = tool_result(dict(error='Companion offline'), True)
                else:
                    try:
                        signal(self.home, self.provider, args['status'])
                        result = tool_result(dict(queued=True, status=args['status']))
                    except OSError:
                        result = tool_result(dict(error='Companion inbox unavailable'), True)
            else:
                return error(-32602, 'Unknown tool or invalid arguments')
        else:
            return error(-32601, 'Method not found')
        return dict(jsonrpc='2.0', id=request_id, result=result)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('provider', choices=PROVIDERS)
    bridge = Bridge(Path.home() / '.mx-keypad', parser.parse_args().provider)
    os.umask(0o077)
    stream = sys.stdin.buffer
    while True:
        line = stream.readline(MAX_LINE)
        if not line:
            return
        try:
            if len(line) == MAX_LINE:
                while line and not line.endswith(b'\n'):
                    line = stream.readline(MAX_LINE)
                raise ValueError('Message too large')
            response = bridge.handle(json.loads(line))
        except (ValueError, RecursionError):
            response = dict(jsonrpc='2.0', id=None, error=dict(code=-32700, message='Parse error'))
        if response is not None:
            print(json.dumps(response, separators=(',', ':')), flush=True)


if __name__ == '__main__':
    main()
