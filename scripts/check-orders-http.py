#!/usr/bin/env python3
"""Exercise the orders HTTP sample with fresh databases and a warehouse restart."""
import concurrent.futures
import contextlib
import json
import re
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ORDER = {'customer': 'ada', 'item': 'widget', 'quantity': 2, 'unitPrice': 40}


@contextlib.contextmanager
def server(folder):
    log = folder / 'server.log'
    with log.open('w') as output:
        process = subprocess.Popen(
            ['dotnet', 'Workflows.Orders.FSharp.dll', '--urls', 'http://127.0.0.1:0'],
            cwd=folder, stdout=output, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 60
            while process.poll() is None and time.monotonic() < deadline:
                listening = re.search(r'Listening on (http://127\.0\.0\.1:\d+)', log.read_text())
                if listening:
                    yield listening[1]
                    return
                time.sleep(0.1)
            raise AssertionError('Orders server failed to start')
        except Exception:
            print(log.read_text(), flush=True)
            raise
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=25)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def request(base, path, expected, body=None):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(base + path, data, headers={'Content-Type': 'application/json'})
    try:
        response = urllib.request.urlopen(req, timeout=45)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        raw = response.read()
        assert response.status == expected, (path, response.status, raw)
        return json.loads(raw), response.headers.get('Location')


with tempfile.TemporaryDirectory(prefix='fcqrs-orders-http-') as temp:
    folder = Path(temp)
    subprocess.run(['dotnet', 'publish', 'samples/workflows/orders', '-c', 'Release', '-o', temp],
                   cwd=ROOT, check=True, timeout=300)
    path = '/orders/a%3Fb'
    warehouse = '/warehouse/reservations'
    reservation = {'idempotencyKey': 'order/a?b/0', 'item': 'widget', 'quantity': 2}
    with server(folder) as base:
        for invalid in ('o%231', 'o~1', '%20'):
            url = '/orders/' + invalid
            request(base, url, 400, ORDER)
            request(base, url, 400)
            request(base, url + '/result', 400)

        # The warehouse accepts the request before the workflow has a stored result.
        # Concurrent copies and a later call from the restarted app must all agree.
        with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
            calls = [pool.submit(request, base, warehouse, 200, reservation) for _ in range(8)]
            ids = {call.result()[0]['reservationId'] for call in calls}
        assert len(ids) == 1, ids
        original = next(iter(ids))
        other, _ = request(base, warehouse, 200, dict(reservation, idempotencyKey='order/other/0'))
        assert other['reservationId'] != original, other

    with server(folder) as base:
        started, location = request(base, path, 202, ORDER)
        assert started == {'id': 'a?b', 'started': True} and location == path, (started, location)
        result, _ = request(base, location + '/result', 200)
        assert result == {'outcome': 'finished', 'result': {'reservation': original}}, result
        status, _ = request(base, location, 200)
        assert status == {'id': 'a?b', 'status': 'Completed'}, status
        repeated, _ = request(base, path, 200, ORDER)
        assert repeated['started'] is False, repeated
        request(base, warehouse, 409, dict(reservation, quantity=3))

print('Orders HTTP validation, locations and reservation replay passed.')
