import base64
import contextlib
import io
from pathlib import Path
import runpy
import tempfile
import unittest

main = runpy.run_path(str(Path(__file__).with_name('profiles.py')))['main']
PNG = base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=')


class Profiles(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.home = Path(temp.name)
        self.root = self.home / 'settings'

    def call(self, *args):
        out = io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(out):
            main(list(args), self.root)
        return out.getvalue()

    def test_assign_rename_clear(self):
        src = self.home / 'my icon.png'
        src.write_bytes(PNG)
        self.call('set', '2', 'example', '--name', 'Personal', '--icon', str(src))
        self.call('set', '1', 'studio')
        self.call('set', '2', 'example', '--name', 'Side projects')
        self.assertIn('Side projects example [icon]', self.call('list'))
        self.assertEqual((self.root / 'workspace2.png').read_bytes(), PNG)
        self.call('clear', '2')
        self.assertEqual((self.root / 'owners.txt').read_text(), 'studio\n\n')
        self.assertFalse((self.root / 'workspace2.png').exists())
        self.assertTrue(src.exists())

    def test_workflows(self):
        self.call('workflow', '9', 'studio/app/build.yaml')
        self.assertIn('CI 9  studio/app/build.yaml', self.call('list'))
        self.call('clear-workflow', '9')
        self.assertNotIn('build.yaml', self.call('list'))

    def test_invalid_data(self):
        src = self.home / 'bad.png'
        src.write_bytes(PNG[:-4])
        for args in [('set','1','..'), ('set','1','user','--name','a\tb'),
                     ('set','1','user','--icon',str(src)), ('workflow','1','org/../x.yml')]:
            with self.assertRaises(SystemExit):
                self.call(*args)
        self.assertFalse(self.root.exists())
