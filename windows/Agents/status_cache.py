"""Record only numeric usage and validated display settings, for an optional Windows status-line hook."""
import hashlib
import json
import math
import re
import os
from pathlib import Path
import sys
import tempfile
sys.path.insert(0,str(Path(__file__).resolve().parent))
import mx_win

def number(value):
    return type(value) in (int,float) and math.isfinite(value)

def store(root,name,data):
    root.mkdir(mode=0o700,parents=True,exist_ok=True)
    if any(p.is_symlink() or getattr(p.stat(),'st_file_attributes',0)&0x400 for p in (root,root.parent)):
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

if __name__=='__main__':
    # Explicit opt-in only. May be called by an existing status line without replacing it.
    try:
        cache(sys.stdin.buffer.read(2*1024*1024),mx_win.cache(Path.home()))
    except (OSError,ValueError,AttributeError,TypeError):
        pass
