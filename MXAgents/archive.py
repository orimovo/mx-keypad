"""Codex archive actions. SQLite is read only. The native app-server owns every move."""
import json
import os
import re
import select
import sqlite3
import subprocess
import sys
import time
from contextlib import closing, contextmanager
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import sessions

CLI = '/Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS/codex'
ROOTS = """
    t.source IN ('cli','vscode','{"custom":"atlas"}','{"custom":"chatgpt"}')
    AND t.agent_path IS NULL AND t.attached_thread_parent_id IS NULL
    AND NOT EXISTS (SELECT 1 FROM thread_spawn_edges e WHERE e.child_thread_id=t.id)
"""


@contextmanager
def database(home):
    with closing(sqlite3.connect((home/'state_5.sqlite').as_uri()+'?mode=ro',
                                 uri=True,timeout=.4)) as db:
        db.execute('PRAGMA query_only=ON')
        db.execute('ATTACH DATABASE ? AS hist', ((home/'thread_history_1.sqlite').as_uri()+'?mode=ro',))
        yield db


def archived(home,scope):
    if scope not in ('All','Workspace1','Workspace2'):
        return
    with database(home) as db:
        # Never select the preview, message content or auto-filled title. Some
        # clients also populate name from the first message, so exclude that.
        rows=db.execute("""
            SELECT t.id,t.cwd,t.git_origin_url,t.created_at,t.model,t.reasoning_effort,
               CASE WHEN length(t.name)<=180 AND instr(trim(coalesce(t.first_user_message,'')),trim(t.name))!=1
                    THEN t.name END
            FROM threads t WHERE t.archived=1 AND """+ROOTS+
            " ORDER BY t.archived_at DESC, t.updated_at DESC, t.id").fetchall()
    scopes={}
    for ident,cwd,origin,created,model,effort,name in rows:
        if not re.fullmatch(sessions.UUID,ident) or not isinstance(cwd,str):
            continue
        if (cwd,origin) not in scopes:
            scopes[cwd,origin]=sessions.workspace(cwd,origin or '')
        area=scopes[cwd,origin]
        if scope!='All' and scope!=area:
            continue
        label=sessions.display_name(name,Path(cwd).name or 'Codex')
        row=['Codex',ident,'Archived',label,cwd,'codex://threads/'+ident,area,'-',
             str(sessions.started(created)),'-1',sessions.setting(model),'-',sessions.setting(effort)]
        if all(all(c.isprintable() for c in value) for value in row):
            yield row


class Server:
    """One isolated stdio connection with a bounded lifetime and no model calls."""
    def __init__(self,home):
        self.home=home
        self.seq=0
        self.buffer=b''

    def __enter__(self):
        self.deadline=time.monotonic()+10
        self.process=subprocess.Popen(
            [CLI,'app-server','--stdio'], cwd=self.home, stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            env=dict(os.environ,CODEX_HOME=str(self.home)))
        return self

    def __exit__(self,*exc):
        p=self.process
        p.stdin.close()
        try:
            p.wait(timeout=1)
        except subprocess.TimeoutExpired:
            p.terminate()
            try:
                p.wait(timeout=.5)
            except subprocess.TimeoutExpired:
                p.kill()
                p.wait()
        finally:
            p.stdout.close()

    def send(self,message):
        self.process.stdin.write((json.dumps(message)+'\n').encode())
        self.process.stdin.flush()

    def call(self,method,params):
        if self.deadline<=time.monotonic():
            raise TimeoutError
        self.seq+=1
        self.send(dict(method=method,params=params,id=self.seq))
        fd=self.process.stdout.fileno()
        while True:
            remaining=self.deadline-time.monotonic()
            if remaining<=0:
                raise TimeoutError
            if b'\n' not in self.buffer:
                if not select.select([fd],[],[],remaining)[0]:
                    raise TimeoutError
                chunk=os.read(fd,65536)
                if not chunk or len(self.buffer)>16*1024*1024:
                    raise OSError('missing or oversized server response')
                self.buffer+=chunk
                continue
            line,self.buffer=self.buffer.split(b'\n',1)
            message=json.loads(line)
            if 'method' in message:
                if 'id' in message:
                    raise OSError('unexpected server request')
                continue
            if message.get('id')!=self.seq or 'error' in message:
                raise OSError('app-server request failed')
            return message['result']

    def initialize(self):
        hello=self.call('initialize',{'clientInfo':{'name':'mx_agents','version':'1.0'}})
        if Path(hello['codexHome']).resolve()!=self.home:
            raise OSError('different Codex home')
        self.send(dict(method='initialized'))


def busy(db,ident):
    # Native archive also traverses spawned threads. Guard the entire tree,
    # including questions waiting for input, before submitting the root ID.
    return db.execute("""
        WITH RECURSIVE family(id) AS (
            SELECT ?
            UNION SELECT e.child_thread_id FROM thread_spawn_edges e JOIN family f ON e.parent_thread_id=f.id
            UNION SELECT t.id FROM threads t JOIN family f ON t.attached_thread_parent_id=f.id
        )
        SELECT EXISTS (
            SELECT 1 FROM family f JOIN hist.thread_turns h ON h.rowid=(
              SELECT rowid FROM hist.thread_turns WHERE thread_id=f.id ORDER BY rollout_ordinal DESC LIMIT 1)
            WHERE h.status NOT IN ('completed','failed','interrupted','cancelled','canceled')
        )""",(ident,)).fetchone()[0]


def check(home,ident,was_archived):
    with database(home) as db:
        row=db.execute('SELECT t.rollout_path FROM threads t WHERE t.id=? AND t.archived=? AND '+ROOTS,
                       (ident,was_archived)).fetchone()
        if not row:
            return 'changed',None
        path=Path(row[0])
        base=home/('archived_sessions' if was_archived else 'sessions')
        if (not path.name.endswith('-'+ident+'.jsonl') or path.is_symlink()
                or not path.is_file() or base not in path.resolve().parents):
            return 'changed',None
        return ('busy' if busy(db,ident) else 'ok'),path.resolve()


def change(home,action,ident):
    if action not in ('archive','unarchive') or not re.fullmatch(sessions.UUID,ident):
        return 'failed'
    was_archived=action=='unarchive'
    guard,path=check(home,ident,was_archived)
    if guard!='ok':
        return guard
    with Server(home) as server:
        server.initialize()
        thread=server.call('thread/read',{'threadId':ident,'includeTurns':False})['thread']
        if thread['id']!=ident or Path(thread['path']).resolve()!=path or thread.get('ephemeral'):
            return 'changed'
        if thread['status']['type'] not in ('idle','notLoaded'):
            return 'busy'
        guard,current=check(home,ident,was_archived)
        if guard!='ok':
            return guard
        if current!=path:
            return 'changed'
        result=server.call('thread/'+action,{'threadId':ident})
        if was_archived and result['thread']['id']!=ident:
            return 'failed'
    # Verify the persisted postcondition without retrying a mutation.
    state,_=check(home,ident,not was_archived)
    return 'ok' if state=='ok' else 'failed'


def main(args):
    listing=args[:1]==['list']
    try:
        home=Path(os.environ.get('CODEX_HOME') or Path.home()/'.codex').resolve()
        if listing and len(args) in (2,3) and args[1]=='Codex':
            return '\n'.join('\t'.join(row) for row in archived(home,args[2] if len(args)==3 else 'All'))
        if not listing and len(args)==3 and args[1]=='Codex':
            return change(home,args[0],args[2])
    except (OSError,ValueError,KeyError,TypeError,RuntimeError,AttributeError,sqlite3.Error,subprocess.SubprocessError):
        pass
    return '' if listing else 'failed'


if __name__=='__main__':
    output=main(sys.argv[1:])
    if output:
        print(output)
