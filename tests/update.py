"""Run the packaged updater against a loopback release, including rollback guards."""
import hashlib
import io
import json
import os
import subprocess
import sys
import tempfile
import threading
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


class Release(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        state = self.server
        state.requests.append(self.path)
        if self.path == '/latest':
            data = json.dumps(dict(tag_name=state.tag, assets=[
                dict(name=state.asset, digest='sha256:' + state.digest),
                dict(name=state.asset + '.sha256')])).encode()
        elif self.path == f'/{state.tag}/{state.asset}.sha256':
            data = state.digest.encode()
        elif self.path == f'/{state.tag}/{state.asset}':
            data = state.package
        else:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def main():
    bundle = Path(sys.argv[1]).resolve()
    exe = 'dm-mcp.exe' if os.name == 'nt' else 'dm-mcp'
    with (tempfile.TemporaryDirectory(prefix='dm update ') as temp,
          ThreadingHTTPServer(('127.0.0.1', 0), Release) as server,
          zipfile.ZipFile(bundle) as archive):
        root = Path(temp)
        install = root / 'installation'
        journal = root / 'journal'
        journal.mkdir()
        env = {k: v for k, v in os.environ.items() if not k.startswith('DM_MCP_')}
        env.update(DM_MCP_REFACTOR_JOURNAL_DIR=str(journal), NO_PROXY='127.0.0.1')
        server.asset = bundle.name
        server.tag = tag = archive.read('version.txt').decode().strip()
        server.digest = Path(str(bundle) + '.sha256').read_text().strip()
        server.package = bundle.read_bytes()
        server.requests = []
        threading.Thread(target=server.serve_forever, daemon=True).start()
        base = f'http://127.0.0.1:{server.server_port}'
        # Patch only this disposable copy. The production endpoint cannot be
        # redirected through MCP input or environment configuration.
        script = archive.read('update.ps1').decode('utf-8-sig')
        script = script.replace('https://api.github.com/repos/Dominig12/DM-MCP/releases/latest', base + '/latest')
        script = script.replace('https://github.com/Dominig12/DM-MCP/releases/download', base)
        assert 'https://' not in script
        updater = root / 'update.ps1'
        updater.write_text(script, encoding='utf-8')
        command = ['pwsh', '-NoLogo', '-NoProfile', '-NonInteractive', '-File']

        def run(*options, error=None):
            result = subprocess.run([*command, updater, '-InstallDir', install, *options],
                                    env=env, capture_output=True, timeout=30)
            if error:
                assert result.returncode and error.encode() in result.stderr, result
            else:
                assert result.returncode == 0, result

        old = install / 'app'
        old.mkdir(parents=True)
        (old / exe).write_bytes(b'original')
        local = old / 'version.txt'
        local.write_text(tag + '-local+abc')
        run('-Startup')
        local.write_text('v0.1.100000-local+abc')
        run('-Startup')
        assert server.requests == ['/latest'] * 2
        local.write_text('v0.1.0')
        marker = install / 'active.txt'
        receipt = journal / 'dm-mcp-rename-abc.json'
        receipt.write_text('retain')
        run('-Startup', error='recovery journal')
        assert receipt.read_text() == 'retain'
        receipt.rename(journal / (receipt.name + '.lock'))
        original = server.package
        server.package = b'wrong bytes'
        run('-Startup', error='Invalid release checksum')
        stub = io.BytesIO()
        with zipfile.ZipFile(stub, 'w') as bad:
            bad.writestr(exe, b'incomplete')
        server.package = stub.getvalue()
        server.digest = hashlib.sha256(server.package).hexdigest()
        run('-Startup', error='Missing release file')
        assert not marker.exists() and (old / exe).read_bytes() == b'original'
        server.package = original
        server.digest = hashlib.sha256(original).hexdigest()
        server.tag = 'v0.1.100001'
        run('-Startup', error='Invalid package version')
        server.tag = tag
        assert not marker.exists() and (old / exe).read_bytes() == b'original'
        run('-Startup')
        active = install / marker.read_text()
        assert active.name == 'app.alt' and (active / 'version.txt').read_text().strip() == tag
        assert (old / exe).read_bytes() == b'original'
        assert all((install / f).is_file() for f in ['start.ps1', 'update.ps1', 'usage.py'])
        assert json.loads((install / 'last-update.json').read_bytes())['status'] == 'installed'
        env['DM_MCP_AUTO_UPDATE'] = '0'
        version = subprocess.check_output([*command, install / 'start.ps1', '--version'], env=env, timeout=15)
        assert version.decode().strip() == tag[1:] + '.0', version
        # While the previous slot is leased a second update must not replace it.
        # Concurrent startup must also skip a busy installer without any network I/O.
        env.update(INSTALL=str(install), UPDATER=str(updater))
        before = len(server.requests)
        subprocess.run([*command[:-1], '-Command', """
            $ErrorActionPreference = 'Stop'
            $lock = [IO.File]::Open((Join-Path $env:INSTALL '.update.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
            try { & $env:UPDATER -InstallDir $env:INSTALL -Startup } finally { $lock.Dispose() }
            $lease = [IO.File]::Open((Join-Path $env:INSTALL '.app.lock'), 'OpenOrCreate', 'Read', 'Read')
            try {
                try { & $env:UPDATER -InstallDir $env:INSTALL -Force -SkipDependencies }
                catch [IO.IOException] { exit 0 }
                throw 'Installation replaced a leased slot'
            } finally { $lease.Dispose() }
        """], env=env, check=True, timeout=15)
        assert server.requests[before:] == ['/latest']
        assert marker.read_text() == 'app.alt' and (old / exe).read_bytes() == b'original'
        run('-Force', '-SkipDependencies')
        assert marker.read_text() == 'app' and (active / exe).is_file()
        saved, = install.glob('app.saved-*')
        assert (saved / exe).read_bytes() == b'original'
        assert not list(install.glob('.stage-*'))
        server.shutdown()
    print('Release versions, checksum, package, journal, slot switch and legacy preservation passed.')


if __name__ == '__main__':
    main()
