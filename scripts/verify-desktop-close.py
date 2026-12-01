"""Exercise the Windows title-bar close menu and real services using only isolated test profiles.

Usage: python scripts/verify-desktop-close.py <installed orchestra.exe or Orchestra.Cli.dll>
"""
import argparse
import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
from urllib.request import urlopen

user32 = ctypes.windll.user32
callback = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
user32.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
user32.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
user32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]


def windows(parent=0):
    result = []

    @callback
    def collect(hwnd, _):
        text = ctypes.create_unicode_buffer(512)
        user32.GetWindowTextW(hwnd, text, len(text))
        pid = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        result.append((hwnd, text.value.replace('&', ''), pid.value))
        return True

    if parent:
        user32.EnumChildWindows(wintypes.HWND(parent), collect, 0)
    else:
        user32.EnumWindows(collect, 0)
    return result


def until(check, description, timeout=18):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = check()
        if value:
            return value
        time.sleep(0.08)
    raise AssertionError('Timed out: ' + description)


def choose(window, action, original_host=True):
    hwnd, _, pid = window
    # SC_CLOSE is the system command used by the title bar and Alt+F4.
    assert user32.PostMessageW(hwnd, 0x0112, 0xF060, 0)
    dialog = until(lambda: next((h for h, s, p in windows() if s == 'Close Orchestra' and p == pid), None), 'native close dialog')
    contents = windows(dialog)
    names = [name for _, name, _ in contents]
    assert all(name in names for name in ('Disconnect', 'Stop Orchestra and close', 'Cancel')), names
    # TaskDialog text is a DirectUI accessibility element, not a window caption.
    stop_button = next(h for h, name, _ in contents if name == 'Stop Orchestra and close')
    assert bool(user32.IsWindowEnabled(wintypes.HWND(stop_button))) == original_host
    read_text = ("Add-Type -AssemblyName UIAutomationClient; $d=[Windows.Automation.AutomationElement]::FromHandle([IntPtr]" + str(dialog) + "); "
                 "$d.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object {$_.Current.Name + '|' + $_.Current.AutomationId}")
    text = subprocess.check_output(['powershell.exe', '-NoProfile', '-NonInteractive', '-Command', read_text], creationflags=subprocess.CREATE_NO_WINDOW, timeout=12)
    assert (b'Running workflows: 0' if original_host else b'cannot stop the original Portal') in text, text
    # TDM_CLICK_BUTTON is TaskDialog's documented button action. Unlike BM_CLICK it also
    # works when another process has the foreground. Use the actual labeled button's ID.
    match = re.search(rb'^' + re.escape(action.encode()) + rb'\|CommandButton_(\d+)\r?$', text, re.MULTILINE)
    assert match, text
    assert user32.PostMessageW(dialog, 0x0400 + 102, int(match[1]), 0)
    until(lambda: not any(h == dialog and n == 'Close Orchestra' and p == pid for h, n, p in windows()), 'close dialog dismissed')


def verify(tool, background, actionview=None, playwright=None):
    tmp = Path(os.environ['LOCALAPPDATA'], 'Temp', 'opencode')
    with tempfile.TemporaryDirectory(prefix='orchestra-close-', dir=tmp if tmp.is_dir() else None) as root:
        root = Path(root)
        cfg = root / 'orchestra.json'
        sockets = [socket.socket() for _ in range(3)]
        try:
            for sock in sockets: sock.bind(('127.0.0.1', 0))
            port, board_port, test_port = [sock.getsockname()[1] for sock in sockets]
        finally:
            for sock in sockets: sock.close()
        url = f'http://127.0.0.1:{port}'
        title = f'Orchestra — 127.0.0.1:{port}'
        cfg.write_text(json.dumps({'urls': url, 'dataPath': str(root/'data'), 'logLevel': 'Warning'}))
        (root/'data').mkdir()
        (root/'data/portal-onboarding.json').write_text(json.dumps({'showWelcome': False}))
        entry = root / 'service.cjs'
        entry.write_text("const fs=require('node:fs'); fs.appendFileSync('starts',process.pid+'\\n');process.stdin.resume();"
                         "process.stdin.on('end',()=>{fs.writeFileSync('eof','yes');process.exit()});console.log('READY');")
        services = [
            {'name': 'fixture', 'type': 'process', 'command': 'node', 'arguments': [str(entry)], 'workingDirectory': str(root),
             'required': True, 'readiness': {'stdoutPattern': '^READY$'}},
            {'name': 'after', 'type': 'command', 'command': 'node', 'arguments': ['-e', "require('node:fs').writeFileSync('hook','yes')"],
             'workingDirectory': str(root), 'runAt': 'afterStop'}]
        if actionview:
            board = f'http://127.0.0.1:{board_port}'
            avconfig = root/'actionview.json'
            avconfig.write_text(json.dumps({'listenUrl': board, 'dataDirectory': str(root/'av-data'), 'watchConfig': False, 'notifications': {'enabled': False}}))
            services.append({'name': 'av', 'type': 'process', 'command': 'dotnet', 'arguments': [str(actionview), '--config=' + str(avconfig)],
                             'workingDirectory': str(root), 'required': True, 'forceKill': True, 'readiness': {'healthCheckUrl': board}, 'ui': {'title': 'ActionView', 'url': board}})
        (root/'orchestra.services.json').write_text(json.dumps({'services': services}))
        env = {k: v for k, v in os.environ.items() if not k.startswith('ORCHESTRA_') and k not in ('ASPNETCORE_URLS', 'DOTNET_URLS')}
        env.update(ORCHESTRA_CONFIG_PATH=str(cfg), XDG_CONFIG_HOME=str(root), DOTNET_ENVIRONMENT='Production', ASPNETCORE_ENVIRONMENT='Production')
        if playwright:
            # Test-only CDP on an ephemeral loopback port of this temporary WebView2 profile.
            env['WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS'] = f'--remote-debugging-port={test_port} --remote-debugging-address=127.0.0.1'
        def verify_view(mode):
            if playwright:
                subprocess.run(['node', Path(__file__).with_name('verify-desktop-view.mjs'), playwright, str(test_port), url, board, mode], check=True, timeout=40)
        def launch(*args):
            subprocess.run([*tool, 'open', '--config', cfg, '--timeout', '40', *args], env=env, cwd=root, check=True, timeout=50)
        def main_windows():
            return [w for w in windows() if w[1] == title]

        state_root = Path(os.environ['LOCALAPPDATA'], 'Orchestra', 'portals')
        identity = hashlib.sha256((str(state_root) + '\n' + str(cfg)).upper().encode()).hexdigest()[:32]
        profile = state_root / identity
        fg = None
        try:
            if not background:
                fg = subprocess.Popen([*tool, 'portal'], env=env, cwd=root, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                until(lambda: (root/'.orchestra.pids.json').exists(), 'foreground service started')
            launch()
            window = until(lambda: next(iter(main_windows()), None), 'desktop window')
            tracker = json.loads((root/'.orchestra.pids.json').read_text())
            if fg:
                assert tracker['ownerPid'] == fg.pid
            launch()
            assert main_windows() == [window], 'a second open should focus the first window'
            verify_view('select')
            choose(window, 'Cancel')
            assert main_windows() == [window], 'Cancel must preserve the same window'
            choose(window, 'Disconnect')
            until(lambda: not main_windows(), 'window disconnected')
            assert json.loads(urlopen(url+'/api/status', timeout=3).read())['status'] == 'running'
            launch()
            window = until(lambda: next(iter(main_windows()), None), 'reopened desktop window')
            assert json.loads((root/'.orchestra.pids.json').read_text()) == tracker
            verify_view('restored')
            choose(window, 'Stop Orchestra and close')
            until(lambda: not any(w[2] == window[2] for w in windows()), 'shutdown completed and window closed')
            assert (root/'eof').read_text() == (root/'hook').read_text() == 'yes'
            assert not (root/'.orchestra.pids.json').exists()
            assert len((root/'starts').read_text().splitlines()) == 1
            if fg:
                assert fg.wait(timeout=5) == 0
            print(('Background' if background else 'Foreground') + ': Cancel, Disconnect, reopen, exact host/service reuse, graceful Stop and afterStop: passed', flush=True)
            if background and not actionview:
                launch()
                stale = until(lambda: next(iter(main_windows()), None), 'stale-window fixture')
                launch('--stop')
                launch('--print-url')  # different host on the same origin, same config
                choose(stale, 'Disconnect', original_host=False)
                assert json.loads(urlopen(url+'/api/status', timeout=3).read())['status'] == 'running'
                print('Restarted host: stale window cannot stop its replacement', flush=True)
        finally:
            # Only ever clean up this fixture's window/host, never an arbitrary Orchestra process.
            for _, _, pid in main_windows():
                subprocess.run(['taskkill', '/pid', str(pid), '/t', '/f'], capture_output=True)
            if fg and fg.poll() is None:
                subprocess.run(['taskkill', '/pid', str(fg.pid), '/t', '/f'], capture_output=True)
            if background:
                launch('--stop')
            for _ in range(60):
                try:
                    if profile.exists(): shutil.rmtree(profile)
                    break
                except OSError:
                    time.sleep(.15)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('tool', type=Path)
    parser.add_argument('--actionview', type=Path)
    parser.add_argument('--playwright', type=Path)
    args = parser.parse_args()
    if bool(args.actionview) != bool(args.playwright): parser.error('Pass both --actionview and --playwright, or neither')
    path = args.tool.resolve(strict=True)
    exe = (['dotnet'] if path.suffix.lower() == '.dll' else []) + [str(path)]
    verify(exe, True, args.actionview.resolve(strict=True) if args.actionview else None, args.playwright.resolve(strict=True) if args.playwright else None)
    verify(exe, False)
