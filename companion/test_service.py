import json
import runpy
import tempfile
import unittest
from pathlib import Path

service = runpy.run_path(str(Path(__file__).with_name('service.py')))

class ServiceTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        service['prepare'](self.root)
        self.state = service['State']()

    def publish(self, now):
        self.state.drain(self.root, now)
        self.state.publish(self.root, now, True)
        return json.loads((self.root/'live.json').read_bytes())['events']

    def test_reject_and_minimise(self):
        valid = dict(provider='Claude', id='test', status='Input', time=10)
        for i,edit in enumerate([dict(prompt='discard',parent='../bad'),dict(id='../bad'),
                                 dict(provider='Other'),dict(status='bad'),dict(time=33)]):
            service['atomic'](self.root/'inbox'/f'{i}.json',dict(valid,**edit))
        self.assertEqual(self.publish(10), [dict(valid,parent=None)])
        self.assertFalse(list((self.root/'inbox').iterdir()))
        self.assertEqual(self.publish(911), [])

    def test_no_resurrection(self):
        for stamp,status in [(3,'End'),(2,'Running'),(3,'Input')]:
            self.state.ingest(dict(provider='Codex',id='thr_test',time=stamp,status=status),4)
        self.assertEqual(self.publish(5), [])
        self.publish(4000)
        self.assertFalse(self.state.latest)

    def test_whisper_separate(self):
        self.state.ingest(dict(provider='Superwhisper',id='desktop',time=11,status='Stop'),11)
        self.assertEqual(self.publish(12), [])
        health=json.loads((self.root/'health.json').read_bytes())
        self.assertTrue(health['ready'] and health['superwhisper'])
        self.assertEqual(health['lastWhisperRequest'],dict(action='Stop',time=11))
