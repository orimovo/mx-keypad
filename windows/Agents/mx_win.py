"""Local Windows paths and process adapters. No shell or working-directory lookup."""
from pathlib import Path
import os
import subprocess
import time

NO_WINDOW = getattr(subprocess, 'CREATE_NO_WINDOW', 0)

def setting(name, fallback):
    path = Path(os.environ.get(name) or fallback)
    return path if path.is_absolute() else fallback

def codex(home):
    return setting('CODEX_HOME', home / '.codex').resolve()

def claude(home):
    return setting('CLAUDE_CONFIG_DIR', home / '.claude')

def cache(home):
    return setting('LOCALAPPDATA', home / 'AppData/Local') / 'MXAgents/Cache'

def desktop(home):
    return setting('APPDATA', home / 'AppData/Roaming') / 'Claude'

def drive(raw):
    # Rust's canonicalize can store extended-length local drive names.
    if isinstance(raw,str) and raw.startswith('\\\\?\\') and raw[5:7]==':\\':
        return raw[4:]
    return raw

def local(path):
    """Avoid following UNC and device paths from untrusted session metadata."""
    return path.is_absolute() and (os.name!='nt' or len(path.drive)==2 and path.drive[1]==':')

def tool(name):
    folders={'git.exe':'Git/cmd', 'gh.exe':'GitHub CLI', 'codex.exe':None}
    preferred=folders[name]
    candidates=[]
    if preferred:
        for env in ('ProgramFiles','ProgramW6432','ProgramFiles(x86)'):
            if os.environ.get(env):
                candidates.append(Path(os.environ[env])/preferred)
    candidates.extend(Path(s.strip('"')) for s in os.get_exec_path() if s)
    for folder in candidates:
        if local(folder) and (folder/name).is_file():
            return str(folder/name)
    raise FileNotFoundError(name)

def running(pid):
    """Only wait on a process handle. os.kill(pid, 0) can terminate it on Windows."""
    if type(pid) is not int or not 1<pid<=0xffffffff:
        return False
    if os.name!='nt':
        # Host-independent synthetic tests use the current process only.
        return pid==os.getpid()
    import ctypes
    from ctypes import wintypes
    kernel=ctypes.WinDLL('kernel32',use_last_error=True)
    open_process=kernel.OpenProcess
    open_process.argtypes=(wintypes.DWORD,wintypes.BOOL,wintypes.DWORD)
    open_process.restype=wintypes.HANDLE
    wait=kernel.WaitForSingleObject
    wait.argtypes=(wintypes.HANDLE,wintypes.DWORD)
    wait.restype=wintypes.DWORD
    close=kernel.CloseHandle
    close.argtypes=(wintypes.HANDLE,)
    close.restype=wintypes.BOOL
    handle=open_process(0x00100000,False,pid) # SYNCHRONIZE
    if not handle:
        return False
    try:
        return wait(handle,0)==258 # WAIT_TIMEOUT
    finally:
        close(handle)

def read_pipe(fd,remaining):
    # Windows select() only supports sockets. Read only immediately available data.
    if os.name!='nt':
        import select
        if not select.select([fd],[],[],remaining)[0]:
            raise TimeoutError
        return os.read(fd,65536)
    import ctypes, msvcrt
    from ctypes import wintypes
    peek=ctypes.WinDLL('kernel32',use_last_error=True).PeekNamedPipe
    peek.argtypes=(wintypes.HANDLE,wintypes.LPVOID,wintypes.DWORD,wintypes.LPVOID,
                   ctypes.POINTER(wintypes.DWORD),wintypes.LPVOID)
    peek.restype=wintypes.BOOL
    handle=msvcrt.get_osfhandle(fd)
    available=wintypes.DWORD()
    deadline=time.monotonic()+remaining
    while time.monotonic()<deadline:
        if not peek(handle,None,0,None,ctypes.byref(available),None):
            raise ctypes.WinError(ctypes.get_last_error())
        if available.value:
            return os.read(fd,min(available.value,65536))
        time.sleep(.015)
    raise TimeoutError
