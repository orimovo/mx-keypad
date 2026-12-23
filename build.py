"""Build and verify the five native Logitech packages after compiling helpers."""
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import zipfile

WIN = os.name == 'nt'
OUT = Path('dist')
TOOL = Path('.tools/logiplugintool' + ('.exe' if WIN else ''))
HELPERS = dict(Agents=['KeyAction','TerminalFocus','ClaudeArchive','Focus'],
               Spotify=['KeyAction','SpotifyControl'], Terminal=['TerminalWindow'],
               Superwhisper=['Editable'], Budsy=['BudsyControl'])


def run(*args):
    subprocess.run(args, check=True)


def package(name):
    plugin = 'MX' + name
    root = Path('build/stage') / plugin
    if root.exists():
        shutil.rmtree(root)
    root.mkdir(parents=True)
    src = Path(plugin)
    shutil.copytree(src/'metadata', root/'metadata')
    if name == 'Terminal':
        shutil.copy2(src/'key.png', root)
    elif WIN and name == 'Superwhisper':
        (root/'keys').mkdir()
        shutil.copy2(src/'keys/Toggle.png', root/'keys')
    else:
        keys = Path('windows/Budsy') if WIN and name == 'Budsy' else src
        shutil.copytree(keys/'keys', root/'keys')
    if name == 'Agents':
        for folder in ('ci','faces'):
            shutil.copytree(src/folder, root/folder)
        shutil.copy2(src/'menus.tsv',root)
        for f in (Path('windows/Agents') if WIN else src).glob('*.py'):
            shutil.copy2(f,root)
        shutil.copy2('ai/cli.py',root)
    if WIN:
        meta = root/'metadata/LoupedeckPackage.yaml'
        text = meta.read_text().replace('pluginFolderMac:', 'pluginFolderWin:')
        text = text.replace('an iTerm2','a Windows Terminal').replace('Background Galaxy Buds controls through Budsy MX.', 'Windows audio and Galaxy Buds Client controls.')
        if name == 'Superwhisper':
            text = text.replace('for Mac.', 'for Windows.').replace('    - NoUserInputEmulation\n','')
        meta.write_text(text)
        if name in ('Agents','Spotify'):
            shutil.copy2('ai/win/KeyAction.exe',root)
        if name == 'Agents':
            shutil.copy2('ai/win/TerminalFocus.exe',root)
            shutil.copy2('windows/Focus/Focus.exe',root)
        if name == 'Spotify':
            for f in ('SpotifyControl.exe','NOTICE.txt'):
                shutil.copy2(Path('windows/Spotify/publish')/f,root)
    else:
        for helper in HELPERS[name]:
            shutil.copy2(Path('build/helpers')/helper,root)
        if name == 'Spotify':
            shutil.copy2(src/'spotify_library.py',root)
    run('dotnet','build','Plugin.csproj','-c','Release','-p:Plugin='+name,'-p:BaseIntermediateOutputPath=build/obj/'+name+'/')
    dll = plugin+'Plugin.dll'
    shutil.copy2(Path('bin/Release/net10.0')/dll,root)
    target = OUT/(plugin+'.lplug4')
    run(TOOL,'pack','./'+root.as_posix(),'./'+target.as_posix())
    run(TOOL,'verify','./'+target.as_posix())
    with zipfile.ZipFile(target) as z:
        if z.testzip() or dll not in z.namelist():
            raise ValueError(target)


if __name__ == '__main__':
    OUT.mkdir(exist_ok=True)
    for name in HELPERS:
        package(name)
    shutil.copytree('companion',OUT/'companion',dirs_exist_ok=True,ignore=shutil.ignore_patterns('__pycache__'))
    (OUT/'SHA256SUMS.txt').write_text(''.join(hashlib.sha256(p.read_bytes()).hexdigest()+'  '+p.name+'\n' for p in sorted(OUT.glob('*.lplug4'))))
