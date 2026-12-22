import contextlib
import importlib.util
import socket
import socketserver
import threading
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location('outbound_proxy', Path(__file__).parents[1] / 'outbound_proxy.py')
proxy = importlib.util.module_from_spec(spec)
spec.loader.exec_module(proxy)


class Fixture(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


class Destination(socketserver.BaseRequestHandler):
    def handle(self):
        data = self.request.recv(8192)
        if data.startswith(b'GET '):
            self.request.sendall(b'HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nlocal')
        else:
            self.request.sendall(b'echo:' + data)


class HttpProxy(socketserver.BaseRequestHandler):
    def handle(self):
        first = self.request.recv(8192)
        self.server.received.append(first)
        if first.startswith(b'CONNECT '):
            self.request.sendall(b'HTTP/1.1 200 Connection established\r\n\r\n')
            data = self.request.recv(8192)
            self.request.sendall(b'echo:' + data)
        else:
            self.request.sendall(b'HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nproxy')


class SocksProxy(socketserver.BaseRequestHandler):
    def handle(self):
        self.server.received.append(proxy.read_exact(self.request, 3))
        self.request.sendall(b'\x05\x00')
        head = proxy.read_exact(self.request, 4)
        length = proxy.read_exact(self.request, 1)[0] if head[3] == 3 else {1: 4, 4: 16}[head[3]]
        self.server.received.append(proxy.read_exact(self.request, length + 2))
        self.request.sendall(b'\x05\x00\x00\x01\x7f\x00\x00\x01\x00\x01')
        request = self.request.recv(8192)
        if request.startswith(b'GET '):
            self.request.sendall(b'HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nsocks')
        else:
            self.request.sendall(b'echo:' + request)


@contextlib.contextmanager
def running(handler, proxy_url=None):
    server = proxy.Server(('127.0.0.1', 0), proxy_url) if proxy_url else Fixture(('127.0.0.1', 0), handler)
    server.received = []
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield server
    finally:
        server.shutdown()
        server.server_close()
        thread.join()


def exchange(port, data):
    with socket.create_connection(('127.0.0.1', port), timeout=3) as conn:
        conn.settimeout(3)
        conn.sendall(data)
        output = bytearray()
        while True:
            chunk = conn.recv(8192)
            if not chunk:
                return bytes(output)
            output.extend(chunk)


class OutboundProxyTests(unittest.TestCase):
    def test_proxy_url_validation(self):
        for invalid in ('http://a', 'http://u:p@a:8080', 'socks5://a:1/path', 'http://localhost:18084', 'socks5://[::1]:18087', 'http://127.0.0.1:18085', 'https://a:80'):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                proxy.parse_proxy(invalid)
        self.assertEqual(('socks5', '::1', 1080), proxy.parse_proxy('socks5://[::1]:1080'))

    def test_http_proxy_routes_local_direct_and_external_via_proxy(self):
        with running(Destination) as target, running(HttpProxy) as external:
            with running(None, f'http://127.0.0.1:{external.server_address[1]}') as router:
                port = router.server_address[1]
                local = exchange(port, f'GET http://127.0.0.1:{target.server_address[1]}/ HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n'.encode())
                self.assertIn(b'local', local)
                self.assertFalse(external.received)
                result = exchange(port, b'GET http://example.invalid/path HTTP/1.1\r\nHost: example.invalid\r\n\r\n')
                self.assertIn(b'proxy', result)
                self.assertTrue(external.received[0].startswith(b'GET http://example.invalid/path '))
                with socket.create_connection(('127.0.0.1', port), timeout=3) as conn:
                    conn.sendall(b'CONNECT example.invalid:443 HTTP/1.1\r\nHost: example.invalid\r\n\r\n')
                    self.assertIn(b'200', conn.recv(4096))
                    conn.sendall(b'hello')
                    self.assertEqual(b'echo:hello', conn.recv(4096))

    def test_socks_proxy_routes_http_and_https(self):
        with running(SocksProxy) as external:
            with running(None, f'socks5://127.0.0.1:{external.server_address[1]}') as router:
                port = router.server_address[1]
                result = exchange(port, b'GET http://example.invalid/path HTTP/1.1\r\nHost: example.invalid\r\n\r\n')
                self.assertIn(b'socks', result)
                with socket.create_connection(('127.0.0.1', port), timeout=3) as conn:
                    conn.sendall(b'CONNECT example.invalid:443 HTTP/1.1\r\nHost: example.invalid\r\n\r\n')
                    self.assertIn(b'200', conn.recv(4096))
                    conn.sendall(b'hello')
                    self.assertEqual(b'echo:hello', conn.recv(4096))
                self.assertIn(b'example.invalid', external.received[1])

    def test_unavailable_proxy_reports_bad_gateway_and_local_still_works(self):
        with socket.socket() as unused:
            unused.bind(('127.0.0.1', 0))
            port = unused.getsockname()[1]
        with running(Destination) as target, running(None, f'http://127.0.0.1:{port}') as router:
            bad = exchange(router.server_address[1], b'GET http://example.invalid/ HTTP/1.1\r\nHost: example.invalid\r\n\r\n')
            self.assertIn(b'502 Bad Gateway', bad)
            good = exchange(router.server_address[1], f'GET http://127.0.0.1:{target.server_address[1]}/ HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n'.encode())
            self.assertIn(b'local', good)


if __name__ == '__main__':
    unittest.main()
