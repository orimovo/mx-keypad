"""MX Companion. One local, per-user event consumer. No sockets or transcript access."""
import argparse
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import tempfile
import time

ROOT = Path.home() / '.mx-keypad'
PROVIDERS = ('Codex','Claude','ChatGPT','Superwhisper')
ID = re.compile(r'[A-Za-z0-9_-]{1,128}')
WINDOWS = os.name == 'nt'


def prepare(root):
    for directory in (root,root/'inbox'):
        directory.mkdir(mode=0o700, parents=True, exist_ok=True)
        if directory.is_symlink() or not directory.is_dir():
            raise ValueError('Invalid companion directory')
        if not WINDOWS:
            if directory.stat().st_uid != os.getuid():
                raise PermissionError('Unexpected owner')
            directory.chmod(0o700)


def atomic(path, data):
    with tempfile.NamedTemporaryFile('w',delete=False,dir=path.parent) as tmp:
        json.dump(data,tmp,separators=(',',':'),allow_nan=False)
    try:
        os.replace(tmp.name,path)
    finally:
        Path(tmp.name).unlink(missing_ok=True)


def whisper_running():
    try:
        if WINDOWS:
            exe = Path(os.environ['SystemRoot'])/'System32/tasklist.exe'
            result = subprocess.run([str(exe),'/FI','IMAGENAME eq superwhisper.exe','/FO','CSV','/NH'],
                stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW,timeout=2)
            return b'"superwhisper.exe"' in result.stdout.lower()
        return subprocess.run(['/usr/bin/pgrep','-iu',str(os.getuid()),'-x','superwhisper'],
                              stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=2).returncode == 0
    except (OSError,subprocess.TimeoutExpired):
        return False


def clean(d,now):
    if not isinstance(d,dict):return
    provider,ident,status,stamp,parent=(d.get(k) for k in ('provider','id','status','time','parent'))
    if provider not in PROVIDERS or not isinstance(ident,str) or not ID.fullmatch(ident):return
    if type(stamp) not in (float,int) or not now-3600 <= stamp <= now+5:return
    if provider in ('ChatGPT','Superwhisper') and ident!='desktop':return
    choices=('Start','Stop','Toggle') if provider=='Superwhisper' else ('Running','Input','Idle','End')
    if status not in choices:return
    if not isinstance(parent,str) or not ID.fullmatch(parent) or parent in (ident,'desktop','-'):parent=None
    return dict(provider=provider,id=ident,status=status,time=stamp,parent=parent)


class State:
    def __init__(self):
        self.latest={}
        self.dirty=True

    def ingest(self,event,now):
        item=clean(event,now)
        if not item:return
        key=(item['provider'],item['id'])
        if key in self.latest and self.latest[key]['time']>=item['time']:return
        self.latest[key]=item
        if len(self.latest)>256:
            del self.latest[min(self.latest,key=lambda k:self.latest[k]['time'])]
        self.dirty=True

    def drain(self,root,now):
        for n,p in enumerate((root/'inbox').glob('*.json')):
            if n>=256:break
            try:
                if p.is_symlink() or not p.is_file() or p.stat().st_size>4096:continue
                self.ingest(json.loads(p.read_bytes()),now)
            except (OSError,ValueError,RecursionError):
                pass
            finally:
                try:p.unlink(missing_ok=True)
                except OSError:pass
        for key,item in list(self.latest.items()):
            if now-item['time']>3600:
                del self.latest[key]
                self.dirty=True

    def publish(self,root,now,running):
        events=[]
        last=None
        for item in self.latest.values():
            if item['provider']=='Superwhisper':
                last={'action':item['status'],'time':item['time']}
                continue
            if item['status']=='End':continue
            ttl=90 if item['id']=='desktop' else {'Running':300,'Idle':45,'Input':900}[item['status']]
            if now-item['time']<=ttl:events.append(item)
        atomic(root/'live.json',dict(time=now,events=events))
        atomic(root/'health.json',dict(time=now,ready=True,superwhisper=running,lastWhisperRequest=last))
        self.dirty=False


def acquire(root):
    f=(root/'service.lock').open('a+b')
    if WINDOWS:
        import msvcrt
        f.seek(0)
        msvcrt.locking(f.fileno(),msvcrt.LK_NBLCK,1)
    else:
        import fcntl
        fcntl.flock(f,fcntl.LOCK_EX|fcntl.LOCK_NB)
    return f


def serve(root):
    prepare(root)
    with acquire(root):
        state=State()
        stop=False
        def finish(*args):
            nonlocal stop
            stop=True
        signal.signal(signal.SIGTERM,finish)
        signal.signal(signal.SIGINT,finish)
        heartbeat=0
        running=False
        try:
            while not stop:
                now=time.time()
                state.drain(root,now)
                if time.monotonic()>=heartbeat:
                    running=whisper_running()
                    heartbeat=time.monotonic()+5
                    state.dirty=True
                if state.dirty:
                    try:state.publish(root,now,running)
                    except PermissionError:pass  # a Windows reader may hold a file briefly
                time.sleep(.25)
        finally:
            atomic(root/'health.json',dict(ready=False,time=time.time(),superwhisper=False))
            (root/'live.json').unlink(missing_ok=True)


def status(root):
    try:
        data=json.loads((root/'health.json').read_bytes())
        if data['ready'] and -2<=time.time()-data['time']<15:
            print('MX Companion online. Superwhisper '+('running' if data['superwhisper'] else 'not running')+'.')
            return 0
    except (OSError,ValueError,KeyError,TypeError):pass
    print('MX Companion offline.')
    return 1


if __name__=='__main__':
    os.umask(0o077)
    parser=argparse.ArgumentParser()
    parser.add_argument('command',choices=('serve','status'))
    args=parser.parse_args()
    if args.command=='status':sys.exit(status(ROOT))
    serve(ROOT)
