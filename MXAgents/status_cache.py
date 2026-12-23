"""Record only numeric usage and validated display settings, then forward the original input to Logitech."""
import hashlib
import json
import math
import re
import os
from pathlib import Path
import subprocess
import sys
import tempfile

def number(value):
    return type(value) in (int,float) and math.isfinite(value)

def store(root,name,data):
    root.mkdir(mode=0o700,parents=True,exist_ok=True)
    if root.is_symlink() or root.stat().st_uid!=os.getuid() or root.stat().st_mode&0o077:
        return
    with tempfile.NamedTemporaryFile(dir=root,mode='w',delete=False) as f:
        json.dump(data,f)
    os.replace(f.name,root/name)

def cache(raw,root):
    event=json.loads(raw)
    limits={}
    for name in ('five_hour','seven_day'):
        sample=(event.get('rate_limits') or {}).get(name) or {}
        used,reset=sample.get('used_percentage'),sample.get('resets_at')
        if number(used) and 0<=used<=100 and number(reset) and reset>0:
            limits[name]=dict(used_percentage=used,resets_at=int(reset))
    if limits:store(root,'claude-limits.json',dict(rate_limits=limits))
    percent=(event.get('context_window') or {}).get('used_percentage')
    sid=event.get('session_id')
    if number(percent) and 0<=percent<=100 and isinstance(sid,str) and sid:
        digest=hashlib.sha256(sid.encode()).hexdigest()
        data=dict(percent=round(percent))
        model=event.get('model')
        effort=event.get('effort')
        if isinstance(model,dict):model=model.get('display_name') or model.get('id')
        if isinstance(effort,dict):effort=effort.get('level')
        mode=event.get('mode')
        if isinstance(model,str) and re.fullmatch(r'(?:Claude[ -])?(?:Opus|Sonnet|Haiku)[- .0-9a-zA-Z()]{0,32}',model,re.I):data['model']=model
        if effort in ('low','medium','high','xhigh','max','minimal'):data['effort']=effort
        if mode in ('plan','default','acceptEdits','auto','code','ask'):data['mode']=mode
        store(root,'context-'+digest+'.json',data)

def forward(raw,root,cmd):
    try:cache(raw,root)
    except Exception:pass # A cache error must never interrupt the original status line.
    return subprocess.run(cmd,input=raw).returncode

if __name__=='__main__':
    home=Path.home()
    sys.exit(forward(sys.stdin.buffer.read(),home/'Library/Caches/MXAgents',
                     ['/bin/sh',str(home/'.claude/claude-desktop/statusline.sh')]))
