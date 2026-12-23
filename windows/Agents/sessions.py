"""Read only local session status metadata. No transcript, user input or secrets leave this process."""
import os,re,sqlite3,json,time,subprocess,uuid,hashlib,sys
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parent))
import mx_win
HOME=Path.home()
UUID=r'[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}'
def workspace(cwd,origin='',home=HOME):
    # Match only explicitly configured GitHub owners.
    try:
        config=home/'.mx-keypad'/'owners.txt'
        if config.stat().st_size>16384:return 'Other'
        owners=[line.strip().split('\t')[0].lower() for line in config.read_text(encoding='utf-8-sig').splitlines()[:2]]
    except (OSError, UnicodeError):return 'Other'
    if not any(owners):return 'Other'
    cwd=mx_win.drive(cwd)
    if not cwd or not mx_win.local(Path(cwd)):return 'Other'
    path=Path(cwd).resolve()
    home=home.resolve()
    if not origin and path.is_dir():
        try:
            r=subprocess.run([mx_win.tool('git.exe'),'-C',str(path),'config','--local','--no-includes','--get','remote.origin.url'],
               capture_output=True,encoding='utf-8',timeout=0.7,creationflags=mx_win.NO_WINDOW,
               env=dict(os.environ,HOME=str(home),GIT_OPTIONAL_LOCKS='0',GIT_TERMINAL_PROMPT='0'))
            origin=r.stdout.strip()
        except (OSError,UnicodeError,subprocess.TimeoutExpired):pass
    if origin:
        match=re.search(r'(?:^|@|://)github\.com[:/]([a-zA-Z0-9][a-zA-Z0-9-]{0,38})/',origin,re.I)
        if match and match[1].lower() in owners:
            return 'Workspace'+str(owners.index(match[1].lower())+1)
    return 'Other'

def hierarchy(rows,active):
    """Yield active nodes and their ancestry once. Ignore malformed parent cycles."""
    emitted=set()
    for ident in active:
        chain=[]
        seen=set()
        while ident in rows and ident not in emitted:
            if ident in seen:
                chain=[]
                break
            seen.add(ident)
            chain.append(ident)
            ident=rows[ident][7]
        for node in reversed(chain):
            row=rows[node]
            parent=rows.get(row[7])
            if parent is None:
                row[7]='-'
            else:
                # Show always opens the owning conversation. Children inherit the session
                # workspace, including worktrees outside their original checkout.
                row[5:7]=parent[5:7]
            emitted.add(node)
            yield row

def display_name(value,fallback):
    if not isinstance(value,str):return fallback
    title=' '.join(value.split())
    if not title or re.search(r'(?:sk-|ghp_|github_pat_|xox[bp]-|Bearer )[^ ]{12,}',title,re.I):return fallback
    return title

def started(value):
    if type(value) not in (int,float):return 0
    if value>10**11:value/=1000
    return int(value) if 0<value<=time.time()+60 else 0

COUNT=re.compile(rb'^\{"timestamp":"[^"]+",(?:"ordinal":\d+,)?"type":"event_msg","payload":\{"type":"token_count",')
TURN=re.compile(rb'^\{"timestamp":"[^"]+",(?:"ordinal":\d+,)?"type":"(?:turn_context","payload":\{|event_msg","payload":\{"type":"task_started",)')

def setting(value):
    if not isinstance(value,str) or not re.fullmatch(r'[A-Za-z0-9_.,:+/()\[\] -]{1,96}',value):return '-'
    return display_name(value,'-')

def rollout_path(root,raw):
    if not raw:return None
    path=Path(mx_win.drive(raw))
    if not mx_win.local(path) or path.suffix!='.jsonl' or path.is_symlink() or (root/'sessions').resolve() not in path.resolve().parents:return None
    return path if path.is_file() else None

def codex_settings(root,raw,turn,offset,model,effort,focused=False):
    """Prefer current-turn settings. The thread defaults can differ from actual use."""
    mode=None
    policy=None
    try:
        path=rollout_path(root,raw)
        if path:
            with path.open('rb') as stream:
                # Active turns may start many megabytes before the end of the file.
                if type(offset) is int and offset>=0:
                    stream.seek(offset)
                    block=stream.read(128*1024)
                else:
                    stream.seek(max(0,os.fstat(stream.fileno()).st_size-512*1024))
                    block=stream.read(512*1024)
            for line in block.splitlines():
                if not TURN.match(line):continue
                try:
                    event=json.loads(line)
                    data=event['payload']
                    if data.get('turn_id')!=turn:continue
                    if event['type']=='turn_context':
                        policy=data.get('approval_policy')
                        model=data.get('model') or model
                        effort=data.get('effort') or data.get('reasoning_effort') or effort
                    collaboration=data.get('collaboration_mode')
                    if isinstance(collaboration,dict):mode=collaboration.get('mode') or mode
                    mode=data.get('collaboration_mode_kind') or mode
                except (ValueError,KeyError,TypeError,AttributeError):continue
    except (ValueError,TypeError,OSError,RuntimeError,OverflowError):pass
    row=[setting(x) for x in (model,mode,effort)]
    if focused:
        row.append({'on-request':'On request','on-failure':'On failure','never':'Never','untrusted':'Untrusted'}.get(str(policy),'-'))
    return row

def codex_context(root,raw):
    """Only decode token-count events from a bounded tail of this rollout."""
    if not raw:return -1
    try:
        path=rollout_path(root,raw)
        if not path:return -1
        with path.open('rb') as stream:
            end=os.fstat(stream.fileno()).st_size
            floor=max(0,end-16*1024*1024)
            while end>floor:
                offset=max(floor,end-256*1024)
                stream.seek(offset)
                # Overlap by the maximum event size for a count across a block edge.
                tail=stream.read(end-offset+65536)
                end=offset
                for line in reversed(tail.splitlines()):
                    if len(line)>65536 or not COUNT.match(line):continue
                    try:
                        info=json.loads(line)['payload']['info']
                        capacity=info.get('model_context_window') or info.get('context_window')
                        count=info['last_token_usage']['total_tokens']
                        if type(capacity) is int and capacity>0 and type(count) is int and count>=0:
                            return min(100,(count*100+capacity//2)//capacity)
                    except (ValueError,KeyError,TypeError,AttributeError):continue
    except (ValueError,TypeError,OSError,RuntimeError):pass
    return -1

def claude_cache(home,ident,start):
    digest=hashlib.sha256(ident.encode('utf-8')).hexdigest()
    path=mx_win.cache(home)/('context-'+digest+'.json')
    try:
        if path.is_symlink() or not path.is_file():return {}
        with path.open('rb') as stream:
            stamp=os.fstat(stream.fileno()).st_mtime
            if stamp<start or not -60<=time.time()-stamp<=6*3600:return {}
            data=json.loads(stream.read(1024))
            return data if isinstance(data,dict) else {}
    except (OSError,TypeError,ValueError):return {}

def claude_context(home,ident,start):
    data=claude_cache(home,ident,start)
    percent=data.get('percent')
    if type(percent) is not int or not 0<=percent<=100:percent=-1
    return [str(percent)]+[setting(data.get(k)) for k in ('model','mode','effort')]

def codex(home,focus=None):
    root=mx_win.codex(home)
    with sqlite3.connect((root/'state_5.sqlite').as_uri()+'?mode=ro',uri=True,timeout=.25) as db:
        db.execute('pragma query_only=1')
        db.execute('attach database ? as hist',((root/'thread_history_1.sqlite').as_uri()+'?mode=ro',))
        # Only accept display metadata, never a prompt or folder as a title.
        cols={c[1] for c in db.execute('pragma table_info(threads)')}
        fields=[x for x in ('name','agent_nickname') if x in cols]
        if {'title','first_user_message'}<=cols:
            fields.append("case when length(title)<=180 and instr(coalesce(first_user_message,''),title)!=1 then title end")
        where="t.updated_at>unixepoch()-86400 and h.status in ('inProgress','waitingForInput','waitingForApproval','blocked')"
        params=()
        if focus:
            kind,ref=focus
            where='t.attached_thread_parent_id is null and e.parent_thread_id is null and t.agent_path is null'
            if 'source' in cols:
                where+=" and t.source not like '%\"subagent\"%'"
            if kind=='id':
                if not re.fullmatch(UUID,ref):return
                where+=' and t.id=? collate nocase'
                params=(ref,)
            else:
                if not fields:return
                db.create_function('display_title',-1,lambda *values:next((title for v in values if (title:=display_name(v,''))),None))
                where+=' and display_title('+','.join(fields)+')=?'
                params=(ref,)
        current=db.execute("""
        select t.id,t.cwd,t.agent_path,coalesce(t.attached_thread_parent_id,e.parent_thread_id,'-'),
           h.turn_id,h.status,t.updated_at,t.git_origin_url
        from threads t left join hist.thread_turns h on h.rowid=(
          select rowid from hist.thread_turns where thread_id=t.id order by rollout_ordinal desc limit 1)
        left join thread_spawn_edges e on e.child_thread_id=t.id
        where t.archived=0 and """+where+(" limit 2" if focus else " order by t.created_at desc"),params).fetchall()
        if focus and len(current)!=1:return
        rows={}
        for ident,cwd,role,parent,turn,state,stamp,origin in current:
            if not re.fullmatch(UUID,ident):continue
            cwd=mx_win.drive(cwd)
            pending=db.execute("""select exists(
                select 1 from hist.thread_items q where q.thread_id=? and q.turn_id=? and q.item_type='agentMessage'
                and json_array_length(q.item_json,'$.questions')>0 and not exists(
                select 1 from hist.thread_items r where r.thread_id=q.thread_id and r.turn_id=q.turn_id
                and r.item_type='userMessage' and r.rollout_ordinal>q.rollout_ordinal
                and instr(r.item_json,'send_user_message_question_reply') and instr(r.item_json,q.item_id)))""",(ident,turn)).fetchone()[0]
            status='Input' if pending or state!='inProgress' else 'Running'
            if state not in ('inProgress','waitingForInput','waitingForApproval','blocked'):status='Idle'
            if time.time()-stamp>3600 and status=='Running':status='Stale'
            rows[ident]=['Codex',ident,status,Path(role or cwd).name or 'Codex',cwd,'codex://threads/'+ident,workspace(cwd,origin,home),parent]

        active=list(rows)
        for node in active:
            parent=rows[node][7]
            while parent not in rows and re.fullmatch(UUID,parent):
                ancestor=db.execute("""
                  select t.cwd,t.agent_path,t.git_origin_url,coalesce(t.attached_thread_parent_id,e.parent_thread_id,'-')
                  from threads t left join thread_spawn_edges e on e.child_thread_id=t.id
                  where t.id=? and t.archived=0""",(parent,)).fetchone()
                if not ancestor:break
                cwd,role,origin,next_parent=ancestor
                cwd=mx_win.drive(cwd)
                rows[parent]=['Codex',parent,'Idle',Path(role or cwd).name or 'Codex',cwd,'codex://threads/'+parent,workspace(cwd,origin,home),next_parent]
                parent=next_parent
        fields.extend(x if x in cols else 'null' for x in ('created_at','rollout_path','model','reasoning_effort'))
        turn_cols={c[1] for c in db.execute('pragma hist.table_info(thread_turns)')}
        offset_field='rollout_byte_offset' if 'rollout_byte_offset' in turn_cols else 'null'
        for ident,row in rows.items():
            *names,created,rollout,model,effort=db.execute('select '+','.join(fields)+' from threads where id=?',(ident,)).fetchone()
            row[3]=next((label for value in names if (label:=display_name(value,''))),row[3])
            row.extend([str(started(created)),str(codex_context(root,rollout))])
            turn,offset=db.execute('select turn_id,'+offset_field+' from hist.thread_turns where thread_id=? order by rollout_ordinal desc limit 1',(ident,)).fetchone() or (None,None)
            row.extend(codex_settings(root,rollout,turn,offset,model,effort,bool(focus)))
        yield from hierarchy(rows,active)

def claude_children(home,root):
    _,ident,_,_,cwd,route,scope,_=root[:8]
    projects=mx_win.claude(home)/'projects'
    folder=projects/re.sub(r'[^a-zA-Z0-9]','-',cwd)/ident/'subagents'
    if not folder.is_dir():
        # Session worktrees may be under a different project slug.
        folder=next(projects.glob('*/'+ident+'/subagents'),None)
    if not folder or folder.is_symlink():return
    namespace=uuid.UUID(ident)
    rows={ident:root}
    active=[]
    for f in folder.glob('agent-*.meta.json'):
        try:
            match=re.fullmatch(r'agent-([a-zA-Z0-9_-]{1,80})\.meta\.json',f.name)
            if not match or f.is_symlink():continue
            agent=match[1]
            m=json.loads(f.read_text(encoding="utf-8"))
            if not isinstance(m,dict):continue
            child=str(uuid.uuid5(namespace,agent))
            parent=m.get('parentAgentId')
            owner=str(uuid.uuid5(namespace,parent)) if isinstance(parent,str) and parent else ident
            kind=m.get('agentType','')
            label=kind if isinstance(kind,str) and re.fullmatch(r'[A-Za-z0-9_.:-]{1,64}',kind) else 'Agent'
            label=display_name(m.get('name'),label)
            state='Idle'
            if not m.get('finished') and not m.get('stoppedByUser'):
                # Only read timestamps from the transcript, never its contents.
                stamp=f.stat().st_mtime
                transcript=f.with_name('agent-'+agent+'.jsonl')
                if transcript.is_file() and not transcript.is_symlink():
                    stamp=max(stamp,transcript.stat().st_mtime)
                if time.time()-stamp<86400:
                    state='Stale' if time.time()-stamp>3600 else 'Running'
                    if m.get('waitingFor') or m.get('pendingToolPermissions') or m.get('status') in ('waiting','blocked'):
                        state='Input'
                    active.append(child)
            rows[child]=['Claude',child,state,label,cwd,route,scope,owner,str(started(m.get('startedAt'))),'-1',setting(m.get('model')),'-',setting(m.get('effort'))]
        except (TypeError,OSError,ValueError):continue
    for row in rows.values():
        if row is not root and row[7] not in rows:row[7]=ident
    for row in hierarchy(rows,active):
        if row is not root:yield row

def desktop_settings(home,host,ident):
    if not re.fullmatch(r'local_[a-zA-Z0-9-]{1,64}',host):return {}
    base=(home/'AppData/Roaming' if os.name=='nt' else home/'Library/Application Support')/'Claude/claude-code-sessions'
    try:
        files=list(base.glob('*/*/'+host+'.json'))
        if len(files)!=1:return {}
        path=files[0]
        if path.is_symlink() or base.resolve() not in path.resolve().parents or path.stat().st_size>4*1024*1024:return {}
        info=json.loads(path.read_bytes())
        if not isinstance(info,dict) or info.get('sessionId')!=host or info.get('cliSessionId')!=ident:return {}
        return {k:info[k] for k in ('model','effort','permissionMode') if isinstance(info.get(k),str)}
    except (OSError,ValueError,RecursionError):return {}

def claude(home,focus=None):
    folder=mx_win.claude(home)/'sessions'
    if not folder.is_dir():raise FileNotFoundError
    for f in sorted(folder.glob('[0-9]*.json')):
        try:
            if not f.stem.isdecimal() or f.is_symlink():continue
            d=json.loads(f.read_text(encoding="utf-8"))
            if d.get('pid')!=int(f.stem) or int(f.stem)<=1:continue
            if not mx_win.running(d['pid']):continue
            ident=d['sessionId'];host=d.get('hostSessionId','')
            if not re.fullmatch(UUID,ident):continue
            if focus:
                kind,ref=focus
                if kind=='title' and display_name(d.get('name'),'')!=ref:continue
                if kind=='id' and not (ident.lower()==ref.lower() or (re.fullmatch(r'local_[a-zA-Z0-9-]{1,64}',ref) and ref==host)):continue
            cwd=mx_win.drive(d['cwd']); status=str(d.get('status','')).lower()
            state='Input' if status in ('blocked','waiting','permission','waitingforinput','needs-input') or d.get('waitingFor') or d.get('pendingToolPermissions') else ('Running' if status in ('busy','active','running') else 'Idle' if status=='idle' else 'Unknown')
            route='claude://code/continue?session='+host if re.fullmatch(r'local_[a-zA-Z0-9-]{1,64}',host) else ''
            start=started(d.get('startedAt'))
            root=['Claude',ident,state,display_name(d.get('name'),Path(cwd).name or 'Claude'),cwd,route,workspace(cwd,home=home),'-',str(start)]
            root.extend(claude_context(home,ident,start))
            if focus:
                meta=desktop_settings(home,host,ident)
                for index,key in [(10,'model'),(12,'effort')]:
                    value=setting(meta.get(key))
                    if value!='-':root[index]=value
                modes={'default':'Ask before edits','acceptEdits':'Accept edits','plan':'Plan mode',
                       'bypassPermissions':'Bypass permissions','auto':'Auto mode','dontAsk':"Don't ask"}
                root.append(modes.get(meta.get('permissionMode'),'-'))
            yield root
            if not focus:yield from claude_children(home,root)
        except (KeyError,TypeError,OSError,ValueError):continue

def focused(provider,line,home=HOME):
    """Resolve one explicit reference. Duplicate titles and missing evidence fail closed."""
    get={'Codex':codex,'Claude':claude}.get(provider)
    parts=line.rstrip('\r\n').split('\t')
    if not get or len(parts)!=2 or parts[0] not in ('title','id'):return []
    kind,ref=parts
    if not ref or len(ref)>1024 or any(ord(c)<32 for c in ref):return []
    if kind=='title':
        ref=display_name(ref,'')
        if not ref:return []
    try:
        matches=list(get(home,(kind,ref)))
        if len(matches)==1 and not any(ord(c)<32 for s in matches[0] for c in s):return matches
    except (OSError,sqlite3.Error,ValueError,TypeError):pass
    return []

def read(home=HOME):
    result={}
    for provider,get in [('Codex',codex),('Claude',claude)]:
        try:
            for row in get(home):
                if any(any(ord(c)<32 for c in s) for s in row):continue
                result[row[1]]=row
        except (OSError,sqlite3.Error,ValueError,TypeError):
            result[provider]=[provider,provider,'Offline',provider,'','','Other','-','0','-1','-','-','-']
    return sorted(result.values(),key=lambda r: (['Input','Running','Offline','Unknown','Idle','Stale'].index(r[2]),r[0],r[3],r[1]))
if __name__=='__main__':
    if len(sys.argv)==1:
        rows=read()
    elif len(sys.argv)==3 and sys.argv[1]=='--focused':
        rows=focused(sys.argv[2],sys.stdin.readline(2048))
    else:sys.exit(2)
    for row in rows:print('\t'.join(row))
