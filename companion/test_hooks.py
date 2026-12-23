"""Offline event and registration tests using only temporary user files."""
import contextlib
import io
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import uuid

HERE = Path(__file__).resolve().parent
setup = runpy.run_path(str(HERE / 'setup_hooks.py'))
hook = runpy.run_path(str(HERE / 'hooks.py'))
SESSION = 'ce67e25a-bb76-413c-89ed-bc6ab4e62029'


class HookTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.home = Path(temp.name)
        self.paths = {'Codex': self.home / '.codex/hooks.json', 'Claude': self.home / '.claude/settings.json'}

    def configure(self, **opts):
        with contextlib.redirect_stdout(io.StringIO()):
            setup['configure'](self.paths, **opts)

    def test_preservation_idempotency_and_removal(self):
        other = {'statusLine': {'type': 'command', 'command': 'other'},
                 'hooks': {'Stop': [{'hooks': [{'type': 'command', 'command': 'keep-me'}]}]}}
        prior = json.dumps(other).encode()
        for path in self.paths.values():
            path.parent.mkdir()
            path.write_bytes(prior)
        self.configure()
        self.assertEqual(self.paths['Codex'].read_bytes(), prior)
        self.configure(apply=True)
        first = [p.read_bytes() for p in self.paths.values()]
        self.configure(apply=True)
        self.assertEqual([p.read_bytes() for p in self.paths.values()], first)
        self.assertEqual([p.read_bytes() for p in self.home.glob('*/*.bak')], [prior, prior])
        self.configure(apply=True, remove=True)
        self.configure(apply=True, remove=True)
        for path in self.paths.values():
            self.assertEqual(json.loads(path.read_bytes()), other)

    def test_registrations_and_private_payloads(self):
        self.configure(apply=True)
        for provider, path in self.paths.items():
            events = json.loads(path.read_bytes())['hooks']
            self.assertEqual(set(events), set(hook['EVENTS'][provider]))
            handler = events['PermissionRequest'][0]['hooks'][0]
            cmd = handler['command']
            if 'args' in handler:
                cmd = [cmd, *handler['args']]
            data = dict(hook_event_name='PermissionRequest', session_id=SESSION,
                        tool_input={'secret': 'do not retain'}, cwd='/sensitive', prompt='private text')
            done = subprocess.run(cmd, cwd=self.home, input=json.dumps(data), text=True, capture_output=True,
                                  shell=isinstance(cmd, str), env=dict(os.environ, MX_HOME=str(self.home)), timeout=5)
            self.assertEqual((done.returncode, done.stdout, done.stderr), (0, '', ''))
            item, = (self.home / 'inbox').iterdir()
            public = json.loads(item.read_bytes())
            self.assertIsInstance(public.pop('time'), float)
            self.assertEqual(public, dict(provider=provider, id=SESSION, status='Input'))
            item.unlink()

    def test_bad_config_no_partial_change(self):
        second = self.paths['Claude']
        second.parent.mkdir()
        for payload in ['{"hooks":{},"hooks":{}}', '{"hooks":{"PostToolUse":{}}}', 'null', '{']:
            second.write_text(payload)
            with self.assertRaises(ValueError):
                self.configure(apply=True)
            self.assertFalse(self.paths['Codex'].exists())
            self.assertEqual(second.read_text(), payload)

    def test_partial_failure_rollback(self):
        def fail_second(path, before, after):
            if path == self.paths['Claude']:
                raise PermissionError()
            setup['replace'](path, before, after)
        with patch.dict(setup['configure'].__globals__, replace=fail_second):
            with self.assertRaises(PermissionError):
                self.configure(apply=True)
        self.assertTrue(all(not p.exists() for p in self.paths.values()))

    def test_children(self):
        make = hook['status_event']
        data = dict(hook_event_name='SubagentStart', session_id=SESSION, agent_id='abc123')
        event = make('Claude', data)
        self.assertEqual(event['id'], str(uuid.uuid5(uuid.UUID(SESSION), 'abc123')))
        self.assertEqual(event['parent'], SESSION)
        self.assertEqual(event['status'], 'Running')
        data.update(hook_event_name='SubagentStop', agent_id=str(uuid.uuid4()))
        event = make('Codex', data)
        self.assertEqual((event['id'], event['parent'], event['status']), (data['agent_id'], SESSION, 'End'))

    def test_ignore_invalid_or_irrelevant(self):
        for changes in [dict(session_id='/tmp/example'), dict(hook_event_name='SubagentStop'),
                        dict(hook_event_name='Notification', notification_type='idle_prompt'),
                        dict(hook_event_name='Unknown'), dict(agent_id='../../evil')]:
            payload = dict(session_id=SESSION, hook_event_name='Stop')
            payload.update(changes)
            self.assertIsNone(hook['status_event']('Claude', payload))


if __name__ == '__main__':
    unittest.main()
