"""MX Spotify library access. Run login CLIENT_ID once from a private terminal."""
import base64
import fcntl
import hashlib
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import re
import secrets
import sys
import tempfile
import time
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

HOME = Path.home() / 'Library/Application Support/MXKeypad/Spotify'
HOST = ('127.0.0.1', 43831)
REDIRECT = 'http://127.0.0.1:43831/callback'
SCOPE = 'user-library-read user-library-modify'
ACCOUNTS = 'https://accounts.spotify.com'
LIBRARY = 'https://api.spotify.com/v1/me/library'


class LoginRequired(Exception):
    pass


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def read(name):
    path = HOME / name
    try:
        info = path.lstat()
    except FileNotFoundError:
        return {}
    if path.is_symlink() or info.st_uid != os.getuid() or info.st_mode & 0o077:
        raise PermissionError()
    return json.loads(path.read_bytes())


def write(name, data):
    with tempfile.NamedTemporaryFile(dir=HOME, mode='w', delete=False) as tmp:
        json.dump(data, tmp)
    os.replace(tmp.name, HOME / name)


def lock():
    handle = (HOME / 'lock').open('a')
    fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
    return handle


def fetch(request):
    with build_opener(NoRedirect()).open(request, timeout=4) as response:
        data = response.read(65536)
        return json.loads(data) if data else None


def token(client, **params):
    body = urlencode(dict(client_id=client, **params)).encode()
    try:
        result = fetch(Request(ACCOUNTS + '/api/token', data=body))
    except HTTPError as err:
        if err.code in (400, 401):
            raise LoginRequired()
        raise
    if set(result.get('scope', SCOPE).split()) != set(SCOPE.split()):
        raise LoginRequired()
    fresh = dict(client=client, access=result['access_token'],
                 refresh=result.get('refresh_token') or params.get('refresh_token'),
                 expires=time.time() + int(result['expires_in']))
    if not fresh['refresh'] or not fresh['access']:
        raise LoginRequired()
    write('auth.json', fresh)
    return fresh


def callback(url, state):
    parsed = urlsplit(url)
    query = parse_qs(parsed.query)
    if parsed.path != '/callback' or query.get('state') != [state]:
        return None
    codes = query.get('code', [])
    return codes[0] if len(codes) == 1 and 'error' not in query else ''


def login(client):
    if not re.fullmatch('[a-zA-Z0-9]{32}', client):
        raise ValueError()
    verifier, state = secrets.token_urlsafe(64), secrets.token_urlsafe(32)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b'=').decode()
    params = dict(client_id=client, response_type='code', redirect_uri=REDIRECT, scope=SCOPE,
                  state=state, code_challenge_method='S256', code_challenge=challenge)

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass  # Never log callback URLs or authorization codes.

        def do_GET(self):
            code = callback(self.path, state) if self.headers.get('Host') == '127.0.0.1:43831' else None
            if code is not None:
                self.server.code = code
            self.send_response(200 if code else 400)
            self.send_header('Content-Type', 'text/plain')
            self.send_header('Cache-Control', 'no-store')
            self.send_header('Referrer-Policy', 'no-referrer')
            self.end_headers()
            self.wfile.write(b'Return to the MX Spotify terminal to check sign-in.' if code else b'Sign-in cancelled or invalid.')

    class Server(HTTPServer):
        def get_request(self):
            connection, peer = super().get_request()
            connection.settimeout(2)
            return connection, peer

        def handle_error(self, *args):
            pass

    with Server(HOST, Handler) as server:
        server.code, server.timeout = None, 1
        print(ACCOUNTS + '/authorize?' + urlencode(params), flush=True)
        until = time.monotonic() + 600
        while server.code is None and time.monotonic() < until:
            server.handle_request()
    if not server.code:
        raise LoginRequired()
    # Do not lock status polling while the user is authorizing.
    with lock():
        write('cache.json', {})
        token(client, grant_type='authorization_code', code=server.code,
              redirect_uri=REDIRECT, code_verifier=verifier)
    return 'connected'


def library(action, uri):
    if action not in ('status', 'save', 'remove') or not re.fullmatch('spotify:track:[a-zA-Z0-9]{22}', uri):
        return 'unknown'
    with lock():
        auth = read('auth.json')
        if not auth or auth.get('invalid'):
            return 'login'
        cache = read('cache.json')
        if cache.get('backoff', 0) > time.time():
            return 'unknown'
        if action == 'status' and cache.get('uri') == uri and cache.get('until', 0) > time.time():
            return cache['state']
        query = '?' + urlencode({'uris': uri})

        def api(method):
            nonlocal auth
            if auth['expires'] <= time.time() + 60:
                auth = token(auth['client'], grant_type='refresh_token', refresh_token=auth['refresh'])
            url = LIBRARY + ('/contains' if method == 'GET' else '') + query
            headers = {'Authorization': 'Bearer ' + auth['access']}
            return fetch(Request(url, headers=headers, method=method))

        try:
            if action != 'status':
                write('cache.json', {})
                api('PUT' if action == 'save' else 'DELETE')
            result = api('GET')
            if not isinstance(result, list) or len(result) != 1 or type(result[0]) is not bool:
                raise ValueError()
            state = 'saved' if result[0] else 'unsaved'
            if action != 'status' and (action == 'save') != result[0]:
                return 'unknown'  # Allow for propagation. Never reverse a write.
            write('cache.json', dict(uri=uri, until=time.time()+45, state=state))
            return state
        except LoginRequired:
            write('auth.json', {'invalid': True})
            raise
        except HTTPError as err:
            if err.code == 401:
                write('auth.json', {'invalid': True})
                return 'login'
            delay = int(err.headers.get('Retry-After', '60')) if err.code == 429 else 10
            write('cache.json', dict(backoff=time.time()+max(1, delay)))
            return 'error'
        except (OSError, ValueError):
            write('cache.json', dict(backoff=time.time()+10))
            return 'error'


def main(args):
    if len(args) != 2:
        return 'error'
    os.umask(0o077)
    HOME.mkdir(mode=0o700, parents=True, exist_ok=True)
    if HOME.is_symlink() or HOME.stat().st_uid != os.getuid() or HOME.stat().st_mode & 0o077:
        return 'error'
    if args[0] == 'login':
        return login(args[1])
    return library(*args)


if __name__ == '__main__':
    try:
        output = main(sys.argv[1:])
    except LoginRequired:
        output = 'login'
    except BlockingIOError:
        output = 'unknown'
    except Exception:
        output = 'error'  # Never include secrets or request details in plugin logs.
    print(output)
    if sys.argv[1:2] == ['login'] and output != 'connected':
        sys.exit(1)
