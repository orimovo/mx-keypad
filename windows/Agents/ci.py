"""Orimovo keypad CI operations. Only the confirmed cancel action can make a write."""
import json
import os
import re
import subprocess
import sys
import time
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parent))
import mx_win


WORKFLOWS = {
    'Keyhop': ('keyhop', 'ci'),
    'VPNhop': ('vpnhop', 'ci'),
    'Deleg8r': ('deleg8r', 'tag-merge'),
    'KScript': ('kscript', 'ci'),
    'kscript-lang': ('kscript-lang', 'ci'),
    'KSLibs': ('kscript-libraries', 'libraries'),
    'HopSQL': ('hopsql', 'ci'),
    'Runner': ('runner-warden', 'ci'),
    'Orimovo': ('mx-keypad', 'build'),
}
ACTIVE = {'queued', 'in_progress', 'pending', 'requested', 'waiting'}
FAILED = {'failure', 'timed_out', 'startup_failure'}


def positive(value):
    return type(value) is int and 0 < value <= 9223372036854775807


class Workflow:
    def __init__(self, key):
        repo, file = WORKFLOWS[key]
        self.repo = 'orimovo/' + repo
        self.base = 'repos/' + self.repo + '/actions/'
        self.file = file + '.yml'
        self.deadline = time.monotonic() + 13

    def request(self, endpoint, method='GET'):
        remaining = self.deadline - time.monotonic()
        if remaining < .25:
            raise TimeoutError
        args = [mx_win.tool('gh.exe'), 'api', '--hostname', 'github.com',
                '--method', method, self.base + endpoint]
        if method == 'POST':
            args.append('--silent')
        result = subprocess.run(
            args, creationflags=mx_win.NO_WINDOW, check=True, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL, timeout=min(remaining, 7),
            env=dict(os.environ, GH_PROMPT_DISABLED='1', GH_NO_UPDATE_NOTIFIER='1',
                     GH_NO_EXTENSION_UPDATE_NOTIFIER='1', GH_PAGER=''))
        if method == 'GET':
            return json.loads(result.stdout)

    def matches(self, run):
        return (isinstance(run, dict)
                and run['repository']['full_name'].lower() == self.repo.lower()
                and run['path'] == '.github/workflows/' + self.file
                and all(positive(run[field]) for field in ('id', 'run_attempt', 'run_number')))

    def latest(self):
        runs = self.request('workflows/' + self.file + '/runs?per_page=1')['workflow_runs']
        if not isinstance(runs, list) or len(runs) != 1 or not self.matches(runs[0]):
            return None
        return runs[0]

    def attempt(self, ident, attempt):
        run = self.request(f'runs/{ident}/attempts/{attempt}')
        if self.matches(run) and run['id'] == ident and run['run_attempt'] == attempt:
            return run

    def logs(self, ident, attempt):
        if not self.attempt(ident, attempt):
            return ''
        first = running = None
        page = 1
        while True:
            url = f'runs/{ident}/attempts/{attempt}/jobs?per_page=100'
            data = self.request(url + (f'&page={page}' if page > 1 else ''))
            jobs = data['jobs']
            for job in jobs:
                if (job['run_id'] != ident or job['run_attempt'] != attempt
                        or not positive(job['id'])):
                    continue
                first = first or job['id']
                if job.get('conclusion') in FAILED:
                    return str(job['id'])
                if job.get('status') == 'in_progress':
                    running = running or job['id']
            if len(jobs) < 100 or page * 100 >= data['total_count']:
                return str(running or first or '')
            page += 1

    def cancel(self, ident, attempt):
        # Never act on cached state or on a different attempt after a rerun.
        run = self.latest()
        if (not run or run['id'] != ident or run['run_attempt'] != attempt
                or run['status'] not in ACTIVE or run['conclusion'] is not None):
            return 'changed'
        self.request(f'runs/{ident}/cancel', 'POST')
        return 'sent'


def summary(run):
    if not run:
        return ''
    state = run.get('conclusion') or run['status']
    if not re.fullmatch('[a-z_]{1,40}', state):
        return ''
    branch = re.sub(r'[^A-Za-z0-9._/+-]', '_', run.get('head_branch') or '-')[:60]
    return f"{run['id']}\t{run['run_attempt']}\t{run['run_number']}\t{state}\t{branch}"


def main(args):
    error = 'failed' if args[:1] == ['cancel'] else ''
    try:
        if len(args) == 2 and args[0] == 'latest':
            return summary(Workflow(args[1]).latest())
        if len(args) != 4 or args[0] not in ('attempt', 'logs', 'cancel'):
            return error
        action, key, *values = args
        if not all(re.fullmatch('[1-9][0-9]{0,18}', v) and positive(int(v)) for v in values):
            return error
        ident, attempt = map(int, values)
        workflow = Workflow(key)
        if action == 'attempt':
            return summary(workflow.attempt(ident, attempt))
        if action == 'logs':
            return workflow.logs(ident, attempt)
        return workflow.cancel(ident, attempt)
    except (OSError, subprocess.SubprocessError, ValueError, TypeError, AttributeError, KeyError):
        return error


if __name__ == '__main__':
    response = main(sys.argv[1:])
    if response:
        print(response)
