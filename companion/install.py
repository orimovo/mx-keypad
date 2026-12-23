"""Install per-user MX Companion on macOS or Windows. No administrator rights required."""
import argparse
import json
import os
from pathlib import Path
import plistlib
import runpy
import shutil
import subprocess
import sys
import tempfile
import time
import uuid

SOURCE=Path(__file__).resolve().parent
HOME=Path.home()
ROOT=HOME/'.mx-keypad'
APP=ROOT/'companion'
WIN=os.name=='nt'
LABEL='com.orimovo.mx-companion'
PY=sys.executable
NAME='orimovo-mx'
ENTRY='mx-keypad@orimovo-mx'


def run(*args):
    subprocess.run([str(x) for x in args],check=True)


def backup(path):
    if path.is_symlink():raise ValueError('Settings path is a link')
    if path.is_file():
        target=ROOT/'backups'
        target.mkdir(mode=0o700,exist_ok=True)
        if target.is_symlink():raise ValueError('Invalid backup location')
        with tempfile.NamedTemporaryFile(dir=target,prefix=path.name+'.',suffix='.bak',delete=False) as tmp:
            tmp.write(path.read_bytes())
        print('Backup:',tmp.name)


def deploy():
    runpy.run_path(str(SOURCE/'service.py'))['prepare'](ROOT)
    if APP.is_symlink():raise ValueError('Invalid companion location')
    if SOURCE!=APP:
        APP.mkdir(exist_ok=True,mode=0o700)
        for f in SOURCE.rglob('*'):
            if f.is_symlink() or '__pycache__' in f.parts or not f.is_file():continue
            target=APP/f.relative_to(SOURCE)
            if target.parent.resolve()!=APP and APP not in target.parent.resolve().parents:raise ValueError('Invalid path')
            target.parent.mkdir(mode=0o700,parents=True,exist_ok=True)
            with tempfile.NamedTemporaryFile(dir=target.parent,delete=False) as tmp:tmp.write(f.read_bytes())
            os.replace(tmp.name,target)
    run(PY,'-IB',APP/'build_marketplace.py')


def startup(remove=False):
    if WIN:
        shortcut=Path(os.environ['APPDATA'])/'Microsoft/Windows/Start Menu/Programs/Startup/Orimovo MX Companion.lnk'
        if remove:
            shortcut.unlink(missing_ok=True)
            print('Startup shortcut removed. Sign out to end the current service.')
            return
        pythonw=Path(PY).with_name('pythonw.exe')
        if not pythonw.exists():raise ValueError('Use a Python installation with pythonw.exe')
        ps=Path(os.environ['SystemRoot'])/'System32/WindowsPowerShell/v1.0/powershell.exe'
        script="""$ErrorActionPreference='Stop';$s=(New-Object -ComObject WScript.Shell).CreateShortcut($env:MX_SHORTCUT);
$s.TargetPath=$env:MX_PY;$s.Arguments=$env:MX_ARGS;$s.WorkingDirectory=$env:MX_DIR;$s.Save()"""
        subprocess.run([ps,'-NoProfile','-NonInteractive','-Command',script],env=dict(os.environ,
            MX_SHORTCUT=str(shortcut),MX_PY=str(pythonw),MX_ARGS=subprocess.list2cmdline(['-IB',str(APP/'service.py'),'serve']),MX_DIR=str(APP)),check=True)
        subprocess.Popen([pythonw,'-IB',str(APP/'service.py'),'serve'],creationflags=subprocess.CREATE_NO_WINDOW)
    else:
        agent=HOME/'Library/LaunchAgents'/(LABEL+'.plist')
        domain='gui/'+str(os.getuid())
        if agent.is_symlink():raise ValueError('Unexpected launch agent link')
        if agent.exists():
            old=plistlib.loads(agent.read_bytes())
            if old.get('Label')!=LABEL or str(APP/'service.py') not in old.get('ProgramArguments',[]):raise ValueError('Unexpected launch agent')
            subprocess.run(['launchctl','bootout',domain+'/'+LABEL],stderr=subprocess.DEVNULL)
        if remove:
            agent.unlink(missing_ok=True)
            return
        agent.parent.mkdir(exist_ok=True,parents=True)
        config=dict(Label=LABEL,ProgramArguments=[PY,'-IB',str(APP/'service.py'),'serve'],
                    RunAtLoad=True,KeepAlive=True,ProcessType='Background',ThrottleInterval=10)
        agent.write_bytes(plistlib.dumps(config))
        run('launchctl','bootstrap',domain,agent)
    for _ in range(60):
        if (ROOT/'health.json').exists() and json.loads((ROOT/'health.json').read_bytes()).get('ready'):
            run(PY,'-IB',APP/'service.py','status')
            return
        time.sleep(.15)
    raise RuntimeError('Service did not start')


def desktop(remove=False):
    path=(Path(os.environ['APPDATA']) if WIN else HOME/'Library/Application Support')/'Claude/claude_desktop_config.json'
    cfg=runpy.run_path(str(APP/'setup_hooks.py'))
    original=cfg['read'](path)
    data=json.loads(original or b'{}',object_pairs_hook=cfg['unique_object'])
    servers=data.setdefault('mcpServers',{})
    spec=dict(command=PY,args=['-IB',str(APP/'mcp_bridge.py'),'Claude'])
    if NAME in servers and servers[NAME]!=spec:raise ValueError('Existing Claude Desktop server differs')
    if remove:servers.pop(NAME,None)
    else:servers[NAME]=spec
    if data==json.loads(original or b'{}'):return
    backup(path)
    path.parent.mkdir(exist_ok=True,parents=True)
    cfg['replace'](path,original,(json.dumps(data,indent=2,ensure_ascii=False)+'\n').encode())


def connect(kind,remove):
    if kind=='desktop':return desktop(remove)
    if kind=='hooks':return run(PY,'-IB',APP/'setup_hooks.py','--apply',*(['--remove'] if remove else []))
    config=Path(os.environ.get('CODEX_HOME') or HOME/'.codex')/'config.toml'
    if kind=='chatgpt':
        markets=json.loads(subprocess.check_output(['codex','plugin','marketplace','list','--json']))['marketplaces']
        existing=next((x for x in markets if x['name']==NAME),None)
        if existing and Path(existing['root'])!=APP/'marketplace':
            raise ValueError('Existing MX marketplace differs')
        if not existing and remove:return
        installed=False
        if existing:
            plugins=json.loads(subprocess.check_output(['codex','plugin','list','--marketplace',NAME,'--json']))
            installed=any(p['pluginId']==ENTRY for p in plugins['installed'])
            if installed and not remove:return
        backup(config)
        if remove:
            if installed:run('codex','plugin','remove',ENTRY)
            run('codex','plugin','marketplace','remove','orimovo-mx')
        else:
            if not existing:run('codex','plugin','marketplace','add',APP/'marketplace')
            run('codex','plugin','add',ENTRY)
        return
    provider='Codex' if kind=='codex' else 'Claude'
    args=['-IB',str(APP/'mcp_bridge.py'),provider]
    claude=Path(os.environ['CLAUDE_CONFIG_DIR'])/'.claude.json' if os.environ.get('CLAUDE_CONFIG_DIR') else HOME/'.claude.json'
    if kind=='codex':
        servers=json.loads(subprocess.check_output(['codex','mcp','list','--json']))
        current=next((s['transport'] for s in servers if s['name']==NAME),None)
    else:
        current=json.loads(claude.read_bytes()).get('mcpServers',{}).get(NAME) if claude.exists() else None
    if current is not None:
        if current.get('command')!=PY or current.get('args')!=args:
            raise ValueError('Existing MX tool connection differs')
        if not remove:return
    elif remove:return
    if kind=='codex':
        backup(config)
        prefix=['codex','mcp','remove' if remove else 'add',NAME]
    else:
        backup(claude)
        prefix=['claude','mcp','remove' if remove else 'add','--scope','user',NAME]
    run(*prefix,*([] if remove else ['--',PY,*args]))


if __name__=='__main__':
    os.umask(0o077)
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('steps',nargs='+',choices=['service','hooks','desktop','chatgpt','codex','claude'])
    parser.add_argument('--remove',action='store_true')
    args=parser.parse_args()
    if not WIN and sys.platform!='darwin':sys.exit('Use macOS or Windows')
    for step in args.steps:
        if step=='service':
            if not args.remove:deploy()
            startup(args.remove)
        else:connect(step,args.remove)
