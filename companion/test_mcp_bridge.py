"""Local tests for stdio framing, privacy and the packaged desktop server."""
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("bridge", HERE / "mcp_bridge.py")
bridge = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(bridge)


def message(method, params=None, ident=1):
    request = dict(jsonrpc='2.0', method=method, params=params or {})
    if ident is not None:
        request.update(id=ident)
    return request


def call(name, **kwargs):
    return message('tools/call', dict(name=name, arguments=kwargs))


def contents(reply):
    return json.loads(reply['result']['content'][0]['text'])


class Tests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.home = self.root / '.mx-keypad'
        self.home.mkdir()
        self.server = bridge.Bridge(self.home, 'ChatGPT')
        self.server.handle(message('initialize'))
        self.beat()

    def beat(self, age=0):
        data = dict(time=time.time()-age, ready=True, superwhisper=True,
                    id='secret', projects=['hidden'], count=10)
        (self.home / 'health.json').write_text(json.dumps(data))

    def test_health_has_only_two_booleans(self):
        result = self.server.handle(call('mx_health'))
        self.assertEqual(contents(result), dict(ready=True, superwhisper=True))
        self.assertNotIn('secret', str(result))
        self.assertNotIn('hidden', str(result))

    def test_stale_health_blocks_signals(self):
        self.beat(age=1000)
        self.assertFalse(contents(self.server.handle(call('mx_health')))['ready'])
        result = self.server.handle(call('mx_signal', status='Input'))
        self.assertTrue(result['result']['isError'])
        self.assertFalse((self.home / 'inbox').exists())

    def test_only_known_status(self):
        for args in [dict(provider='Claude', status='Input'), dict(status='secret'),
                     dict(status='Running', text='secret'), {}, dict(status={})]:
            reply = self.server.handle(call('mx_signal', **args))
            self.assertEqual(reply['error']['code'], -32602)
            self.assertNotIn('secret', str(reply))
        event = call('mx_signal', status='Running')
        del event['id']
        self.assertIsNone(self.server.handle(event))
        self.assertFalse((self.home / 'inbox').exists())

    def test_stdio(self):
        frames = [message('initialize', dict(protocolVersion='2025-03-26')),
                  message('notifications/initialized', ident=None), message('tools/list'),
                  call('mx_health'), call('mx_signal', status='Input'), message('ping')]
        data = b'invalid\n' + b'x' * bridge.MAX_LINE + b'\n' + b''.join(
            json.dumps(frame).encode() + b'\n' for frame in frames)
        for provider in bridge.PROVIDERS:
            proc = subprocess.run([sys.executable, '-IB', str(HERE/'mcp_bridge.py'), provider],
                                  env=dict(os.environ, HOME=str(self.root), USERPROFILE=str(self.root)),
                                  input=data, capture_output=True, timeout=5, check=True)
            rows = [json.loads(line) for line in proc.stdout.splitlines()]
            self.assertEqual(len(rows), 7)
            self.assertEqual([x['error']['code'] for x in rows[:2]], [-32700, -32700])
            self.assertEqual(rows[2]['result']['protocolVersion'], '2025-03-26')
            self.assertEqual([tool['name'] for tool in rows[3]['result']['tools']], ['mx_health', 'mx_signal'])
            self.assertTrue(contents(rows[4])['ready'])
            self.assertTrue(contents(rows[5])['queued'])
            self.assertEqual(rows[6]['result'], {})
            self.assertFalse(proc.stderr)
        files = list((self.home / 'inbox').iterdir())
        self.assertEqual(len(files), 3)
        events = [json.loads(f.read_bytes()) for f in files]
        self.assertEqual(set(x['provider'] for x in events), set(bridge.PROVIDERS))
        for event in events:
            self.assertEqual(set(event), {'provider', 'id', 'status', 'time'})
            self.assertEqual((event['id'], event['status']), ('desktop', 'Input'))

    def test_plugin(self):
        market = HERE/'marketplace'
        catalog = json.loads((market/'.agents/plugins/marketplace.json').read_bytes())
        plugin = market/catalog['plugins'][0]['source']['path']
        manifest = json.loads((plugin/'.codex-plugin/plugin.json').read_bytes())
        config = json.loads((plugin/manifest['mcpServers']).read_bytes())['mcpServers']['mx_keypad']
        self.assertEqual(config['cwd'], '.')
        self.assertEqual(config['args'], ['-IB', 'mcp_bridge.py', 'ChatGPT'])
        self.assertEqual((plugin/'mcp_bridge.py').read_bytes(), (HERE/'mcp_bridge.py').read_bytes())


if __name__ == '__main__':
    unittest.main()
