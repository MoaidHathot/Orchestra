"""Exercise the actual system WebKit window in a CI desktop session, without a real user host."""
import http.server
import os
import queue
import subprocess
import sys
import tempfile
import threading
from pathlib import Path

repo = Path(__file__).resolve().parents[1]
desktop = repo / 'src/Orchestra.Cli/Desktop'
icon = repo / 'src/Orchestra.Portal/portal/public/icons/orchestra-192.png'
rendered = threading.Event()


class Page(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == '/rendered': rendered.set()
        self.send_response(200)
        self.send_header('Content-Type', 'text/html')
        self.end_headers()
        self.wfile.write(b'<title>Window fixture</title><script>fetch("/rendered")</script>')


with http.server.ThreadingHTTPServer(('127.0.0.1', 0), Page) as server, tempfile.TemporaryDirectory() as temp:
    threading.Thread(target=server.serve_forever, daemon=True).start()
    mac = sys.platform == 'darwin'
    shell = ['/usr/bin/osascript', '-l', 'JavaScript', desktop / 'mac.js'] if mac else ['/usr/bin/python3', '-I', desktop / 'linux.py']
    with subprocess.Popen([*shell, f'http://127.0.0.1:{server.server_port}', temp, icon], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, bufsize=1) as p:
        output = queue.Queue()
        def read():
            for line in p.stdout: output.put(line.strip())
            output.put('EOF')
        threading.Thread(target=read, daemon=True).start()
        def send(s): p.stdin.write(s + '\n'); p.stdin.flush()
        def expect(s):
            actual = output.get(timeout=25)
            assert actual == s, (s, actual)
        def xdo(*args): return subprocess.check_output(['xdotool', *args], timeout=10, text=True).strip()
        try:
            expect('ready'); assert rendered.wait(20), 'WebKit did not render the test page'
            send('focus')
            if not mac:
                # This test runs under a private Xvfb display with its own window manager.
                assert os.environ.get('ORCHESTRA_TEST_XVFB') == '1'
                for key, result in [('Escape', 'cancel'), ('alt+s', 'stop')]:
                    window = xdo('search', '--sync', '--onlyvisible', '--name', '^Orchestra$').splitlines()[0]
                    xdo('windowactivate', '--sync', window, 'key', 'alt+F4'); expect('close'); send('prompt {"CanStop":true,"CanForce":false,"Detail":"Running workflows: 2."}')
                    dialog = xdo('search', '--sync', '--onlyvisible', '--name', '^Close Orchestra$').splitlines()[0]
                    xdo('windowactivate', '--sync', dialog, 'key', key); expect(result)
            send('closed'); assert p.wait(timeout=12) == 0
        finally:
            if p.poll() is None: p.kill()
            server.shutdown()
print('Native WebKit window passed.')
