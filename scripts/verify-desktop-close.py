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


def verify_frame(hwnd):
    # Read the policy from the real top-level HWND. DWM may render square corners while snapped/maximized.
    if sys.getwindowsversion().build < 22000: return
    class Contrast(ctypes.Structure):
        _fields_ = [('size', wintypes.UINT), ('flags', wintypes.DWORD), ('scheme', wintypes.LPWSTR)]
    contrast = Contrast(); contrast.size = ctypes.sizeof(contrast)
    assert user32.SystemParametersInfoW(0x0042, contrast.size, ctypes.byref(contrast), 0)
    def attribute(index):
        value = wintypes.DWORD()
        assert ctypes.windll.dwmapi.DwmGetWindowAttribute(wintypes.HWND(hwnd), index, ctypes.byref(value), ctypes.sizeof(value)) == 0
        return value.value
    if not contrast.flags & 1:
        assert attribute(33) == 2, 'round-corner preference'
        assert attribute(20) != 0, 'dark non-client frame'
        # Caption/border colors are SET-only DWM attributes. Verify the actual rendered
        # caption of our isolated window, not a desktop screenshot or a requested color.
        gdi = ctypes.windll.gdi32
        gdi.CreateCompatibleDC.restype = gdi.CreateCompatibleBitmap.restype = gdi.SelectObject.restype = user32.GetWindowDC.restype = wintypes.HANDLE
        rect = wintypes.RECT(); h = wintypes.HWND(hwnd); assert user32.GetWindowRect(h, ctypes.byref(rect))
        width, height = rect.right - rect.left, rect.bottom - rect.top
        dc = wintypes.HANDLE(user32.GetWindowDC(h)); mem = wintypes.HANDLE(gdi.CreateCompatibleDC(dc))
        bmp = wintypes.HANDLE(gdi.CreateCompatibleBitmap(dc, width, height)); old = wintypes.HANDLE(gdi.SelectObject(mem, bmp))
        try:
            assert user32.PrintWindow(h, mem, 2)
            assert any(gdi.GetPixel(mem, width//2, y) == 0x221c1b for y in range(8, 25, 2)), 'rendered caption should match the Portal tab bar'
        finally:
            gdi.SelectObject(mem, old); gdi.DeleteObject(bmp); gdi.DeleteDC(mem); user32.ReleaseDC(h, dc)
    else:
        assert attribute(20) == 0 and attribute(33) == 0, 'let Windows draw its high-contrast frame'
    # Keep the system's resizable frame and minimize/maximize buttons.
    style = user32.GetWindowLongW(wintypes.HWND(hwnd), -16)
    assert style & 0x00070000 == 0x00070000


def dialog_text(dialog):
    read_text = ("[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); Add-Type -AssemblyName UIAutomationClient; $d=[Windows.Automation.AutomationElement]::FromHandle([IntPtr]" + str(dialog) + "); "
                 "$d.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object {$_.Current.Name + '|' + $_.Current.AutomationId}")
    return subprocess.check_output(['powershell.exe', '-NoProfile', '-NonInteractive', '-Command', read_text], creationflags=subprocess.CREATE_NO_WINDOW, timeout=12)


def press(dialog, text, action):
    match = re.search(rb'^' + re.escape(action.encode()) + rb'\|CommandButton_(\d+)\r?$', text, re.MULTILINE)
    assert match, text
    assert user32.PostMessageW(dialog, 0x0400 + 102, int(match[1]), 0)  # TDM_CLICK_BUTTON


def wait_for_buttons(dialog, required):
    def ready():
        rows = windows(dialog)
        return rows if required.issubset({name for _, name, _ in rows}) else None
    return until(ready, 'native task dialog has created its labeled buttons')


def choose(window, action, original_host=True, legacy=False, background=True, confirm=None):
    hwnd, _, pid = window
    assert user32.PostMessageW(hwnd, 0x0112, 0xF060, 0)  # SC_CLOSE, same as the title bar and Alt+F4.
    def find(title): return next((h for h, s, p in windows() if s == title and p == pid), None)
    dialog = until(lambda: find('Close Orchestra'), 'native close dialog')
    required = {'Disconnect', 'Stop Orchestra and close', 'Cancel'}
    if original_host: required.add('Force stop…')
    contents = wait_for_buttons(dialog, required)
    names = [name for _, name, _ in contents]
    assert all(name in names for name in ('Disconnect', 'Stop Orchestra and close', 'Cancel')), names
    assert ('Force stop…' in names) == original_host, names
    stop_button = next(h for h, name, _ in contents if name == 'Stop Orchestra and close')
    stop = original_host and (not legacy or background)
    text = dialog_text(dialog)
    # WinForms applies disabled button states after creating the native controls.
    assert bool(user32.IsWindowEnabled(wintypes.HWND(stop_button))) == stop, (stop, names, text)
    if original_host:
        assert (b'Started in the background' if background else b'Started as a foreground Portal') in text, text
        if stop: assert (b'Running workflows: unknown' if legacy else b'Running workflows: 0') in text, text
    else: assert b'cannot stop the original Portal' in text, text
    press(dialog, text, action)
    until(lambda: not any(h == dialog and n == 'Close Orchestra' and p == pid for h, n, p in windows()), 'close dialog dismissed')
    if action == 'Force stop…':
        force = until(lambda: find('Force stop Orchestra'), 'separate force confirmation')
        wait_for_buttons(force, {'Cancel', 'Force stop and close'})
        text = dialog_text(force)
        assert b'without waiting for cleanup' in text and b'Active work may be lost' in text
        press(force, text, confirm)
        until(lambda: not find('Force stop Orchestra'), 'force confirmation dismissed')


def verify(tool, background, actionview=None, playwright=None, legacy_tool=None, force=False, inbox_alerts=False):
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
                fg = subprocess.Popen([*(legacy_tool or tool), 'portal'], env=env, cwd=root, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                until(lambda: (root/'.orchestra.pids.json').exists(), 'foreground service started')
            elif legacy_tool:
                subprocess.run([*legacy_tool, 'open', '--print-url'], env=env, cwd=root, check=True, timeout=30)
            launch()
            window = until(lambda: next(iter(main_windows()), None), 'desktop window')
            verify_frame(window[0])
            tracker = json.loads((root/'.orchestra.pids.json').read_text())
            if fg:
                assert tracker['ownerPid'] == fg.pid
            launch()
            assert main_windows() == [window], 'a second open should focus the first window'
            verify_view('select-alerts' if inbox_alerts else 'select')
            if inbox_alerts:
                # Windows resolves the same fixed URI as the toast body; never pass a request or credential.
                scheme = 'orchestra-inbox-' + hashlib.sha256(str(cfg).upper().encode()).hexdigest()[:16]
                os.startfile(scheme + ':review')
                verify_view('review')
                assert main_windows() == [window], 'notification must reuse the existing window'
            mode = dict(legacy=bool(legacy_tool), background=background)
            choose(window, 'Cancel', **mode)
            assert main_windows() == [window], 'Cancel must preserve the same window'
            choose(window, 'Disconnect', **mode)
            until(lambda: not main_windows(), 'window disconnected')
            assert json.loads(urlopen(url+'/api/status', timeout=3).read())['status'] == 'running'
            if inbox_alerts:
                # Re-enter the registered command with the fixture-only WebView instrumentation.
                subprocess.run([*tool, '__review-inbox', cfg], env=env, cwd=root, check=True, timeout=40)
            else: launch()
            window = until(lambda: next(iter(main_windows()), None), 'reopened desktop window')
            assert json.loads((root/'.orchestra.pids.json').read_text()) == tracker
            verify_view('review' if inbox_alerts else 'restored')
            held = []
            if force:
                choose(window, 'Force stop…', confirm='Cancel', **mode)
                assert main_windows() == [window] and json.loads(urlopen(url+'/api/status', timeout=3).read())['status'] == 'running'
                kernel = ctypes.windll.kernel32; kernel.OpenProcess.restype = wintypes.HANDLE
                for pid in (tracker['ownerPid'], tracker['processes']['fixture']['processId']):
                    h = kernel.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE only, the fixture's original processes
                    assert h
                    held.append(wintypes.HANDLE(h))
                choose(window, 'Force stop…', confirm='Force stop and close', **mode)
            else: choose(window, 'Stop Orchestra and close', **mode)
            until(lambda: not any(w[2] == window[2] for w in windows()), 'shutdown completed and window closed')
            if force:
                for h in held:
                    try: assert kernel.WaitForSingleObject(h, 5000) == 0
                    finally: kernel.CloseHandle(h)
                assert not (root/'hook').exists(), 'forced termination must not be reported as a graceful shutdown'
            else:
                if not legacy_tool: assert (root/'eof').read_text() == 'yes'
                assert (root/'hook').read_text() == 'yes' and not (root/'.orchestra.pids.json').exists()
            assert len((root/'starts').read_text().splitlines()) == 1
            if fg:
                code = fg.wait(timeout=5)
                assert force or code == 0
            print(('Legacy ' if legacy_tool else '') + ('background' if background else 'foreground') + ': ' + ('cancelled and confirmed force stop' if force else 'graceful stop and afterStop') + ': passed', flush=True)
            if background and not actionview and not legacy_tool and not force:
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
            if inbox_alerts:
                toolpath = Path(tool[-1]); payload = toolpath.parent if toolpath.suffix == '.dll' else next(toolpath.parent.glob('.store/orchestra/*/orchestra/*/tools/net10.0/any'))
                subprocess.run(['pwsh','-NoProfile','-File',Path(__file__).with_name('verify-inbox-toast.ps1'),'-Payload',payload,'-FixtureConfig',cfg],check=True,timeout=15)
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
    parser.add_argument('--inbox-alerts', action='store_true', help='Exercise Windows Notification Center and review-only activation in the isolated desktop fixture')
    parser.add_argument('--legacy-tool', type=Path, help='Optional released 0.16.0 Orchestra.Cli.dll, for a real rolling-upgrade test')
    args = parser.parse_args()
    if bool(args.actionview) != bool(args.playwright): parser.error('Pass both --actionview and --playwright, or neither')
    path = args.tool.resolve(strict=True)
    exe = (['dotnet'] if path.suffix.lower() == '.dll' else []) + [str(path)]
    if args.inbox_alerts and not args.playwright: parser.error('Inbox alerts require ActionView and Playwright')
    verify(exe, True, args.actionview.resolve(strict=True) if args.actionview else None, args.playwright.resolve(strict=True) if args.playwright else None, inbox_alerts=args.inbox_alerts)
    verify(exe, False)
    verify(exe, True, force=True)
    if args.legacy_tool:
        old = ['dotnet', str(args.legacy_tool.resolve(strict=True))]
        verify(exe, True, legacy_tool=old)
        verify(exe, False, legacy_tool=old, force=True)
