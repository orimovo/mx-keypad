"""List local chat metadata and submit an explicitly confirmed native archive action."""
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import sys
import time

HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE))
import archive
import sessions

HOST='local_'+sessions.UUID


def codex(home,scope,archived):
    if archived:
        yield from archive.archived(home,scope)
        return
    with archive.database(home) as db:
        rows=db.execute("""
            SELECT t.id,t.cwd,t.git_origin_url,t.created_at,t.model,t.reasoning_effort,
               CASE WHEN length(t.name)<=180 AND instr(trim(coalesce(t.first_user_message,'')),trim(t.name))!=1
                    THEN t.name END
            FROM threads t WHERE t.archived=0 AND """+archive.ROOTS+
            " ORDER BY t.updated_at DESC, t.id").fetchall()
    scopes={}
    for ident,cwd,origin,created,model,effort,name in rows:
        if not re.fullmatch(sessions.UUID,ident) or not isinstance(cwd,str):
            continue
        if (cwd,origin) not in scopes:
            scopes[cwd,origin]=sessions.workspace(cwd,origin or '')
        area=scopes[cwd,origin]
        if scope!='All' and scope!=area:
            continue
        yield ['Codex',ident,'Idle',sessions.display_name(name,Path(cwd).name or 'Codex'),
               cwd,'codex://threads/'+ident,area,'-',str(sessions.started(created)),'-1',
               sessions.setting(model),'-',sessions.setting(effort)]


def metadata(path):
    if path.is_symlink() or not path.is_file() or not re.fullmatch(HOST,path.stem):
        return None
    try:
        with path.open('rb') as stream:
            item=json.loads(stream.read(2*1024*1024))
        if (isinstance(item,dict) and item.get('sessionId')==path.stem
                and type(item.get('isArchived')) is bool):
            return item
    except (OSError,ValueError):
        pass
    return None


def claude_records(folder):
    for path in folder.glob('*/*/local_*.json'):
        if path.parent.is_symlink() or path.parent.parent.is_symlink():
            continue
        meta=metadata(path)
        if meta is None:
            continue
        cli=meta.get('cliSessionId')
        ident=cli if isinstance(cli,str) and re.fullmatch(sessions.UUID,cli) else path.stem
        yield ident,path,meta


def claude(folder,scope,archived):
    rows=[]
    scopes={}
    for ident,path,meta in claude_records(folder):
        if meta['isArchived']!=archived:
            continue
        origin=meta.get('originCwd') or meta.get('cwd') or ''
        if not isinstance(origin,str):
            continue
        if origin not in scopes:
            scopes[origin]=sessions.workspace(origin)
        area=scopes[origin]
        if scope!='All' and area!=scope:
            continue
        cwd=next((v for v in (meta.get('worktreePath'),meta.get('cwd'),origin)
                  if isinstance(v,str) and v.startswith('/') and Path(v).is_dir()),origin)
        title=meta.get('title') if meta.get('titleSource') in ('auto','user','tool','manual') else None
        label=sessions.display_name(title,Path(origin).name or 'Claude')
        created=sessions.started(meta.get('createdAt'))
        stamp=(meta.get('archiveSetAtMs') if archived else None) or meta.get('lastActivityAt')
        row=['Claude',ident,'Archived' if archived else 'Idle',label,cwd,
             'claude://code/continue?session='+path.stem,area,'-',str(created),'-1',
             sessions.setting(meta.get('model')),'-',sessions.setting(meta.get('effort'))]
        rows.append((stamp if type(stamp) is int else 0,row))
    for _,row in sorted(rows,key=lambda pair:pair[0],reverse=True):
        yield row


def claude_change(folder,action,ident,scope):
    found=[(path,meta) for key,path,meta in claude_records(folder) if key==ident]
    if len(found)!=1:
        return 'changed'
    path,meta=found[0]
    wanted=action=='archive'
    if meta['isArchived']==wanted:
        return 'changed'
    if scope!='All' and sessions.workspace(meta.get('originCwd') or meta.get('cwd'))!=scope:
        return 'changed'
    if wanted:
        active={s[1]:s for s in sessions.claude(Path.home())}
        for entry in active.values():
            if entry[2]=='Idle':
                continue
            top=entry
            while top[7] in active:
                top=active[top[7]]
            if top[1]==ident or top[5].endswith('session='+path.stem):
                return 'busy'
    # The native helper targets the verified host ID, not a mutable title.
    # It does not accept subsequent prompts or remove worktrees.
    try:
        result=subprocess.run([str(HERE/'ClaudeArchive'),'--'+action,path.stem],
                              stdin=subprocess.DEVNULL,stdout=subprocess.PIPE,
                              stderr=subprocess.DEVNULL,timeout=7)
    except subprocess.TimeoutExpired:
        return 'check'
    for _ in range(10):
        latest=metadata(path)
        if latest and latest['isArchived']==wanted:
            return 'ok'
        if result.stdout.strip()!=b'requested':
            break
        time.sleep(.15)
    return 'check'


def main(args):
    if len(args) not in (3,4):
        return 'failed'
    action,provider,*rest=args
    scope=rest[-1]
    if provider not in ('Codex','Claude') or scope not in ('All','Workspace1','Workspace2'):
        return 'failed'
    home=Path(os.environ.get('CODEX_HOME') or Path.home()/'.codex').resolve()
    folder=Path.home()/'Library/Application Support/Claude/claude-code-sessions'
    if action in ('recent','archived') and len(rest)==1:
        old=action=='archived'
        rows=codex(home,scope,old) if provider=='Codex' else claude(folder,scope,old)
        return '\n'.join('\t'.join(row) for row in rows if all(
            isinstance(field,str) and all(c.isprintable() for c in field) for field in row))
    if action not in ('archive','unarchive') or len(rest)!=2:
        return 'failed'
    ident=rest[0]
    if provider=='Codex':
        if not re.fullmatch(sessions.UUID,ident):
            return 'failed'
        if scope!='All':
            with archive.database(home) as db:
                row=db.execute('SELECT cwd,git_origin_url FROM threads WHERE id=?',(ident,)).fetchone()
            if not row or sessions.workspace(row[0],row[1] or '')!=scope:
                return 'changed'
        return archive.change(home,action,ident)
    if not re.fullmatch(r'(?:local_)?'+sessions.UUID,ident):
        return 'failed'
    return claude_change(folder,action,ident,scope)


if __name__=='__main__':
    try:
        output=main(sys.argv[1:])
    except (OSError,TypeError,ValueError,KeyError,AttributeError,RuntimeError,sqlite3.Error):
        output='failed'
    if output:
        print(output)
