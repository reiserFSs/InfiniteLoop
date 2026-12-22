import ipaddress
import select
import socket
import socketserver
import struct
import sys
from urllib.parse import urlsplit


def parse_proxy(value):
    try:
        parsed = urlsplit(value)
        if (parsed.scheme not in ('http', 'socks5') or not parsed.hostname or parsed.port is None
                or parsed.username is not None or parsed.password is not None or parsed.path
                or parsed.query or parsed.fragment or not 1 <= parsed.port <= 65535):
            raise ValueError()
        if is_loopback(parsed.hostname) and parsed.port in (18084, 18085, 18087):
            raise ValueError()
        return parsed.scheme, parsed.hostname, parsed.port
    except (TypeError, ValueError):
        raise ValueError('Invalid outbound proxy address') from None


def is_loopback(host):
    name = host.rstrip('.').lower()
    if name == 'localhost' or name.endswith('.localhost'):
        return True
    try:
        return ipaddress.ip_address(name).is_loopback
    except ValueError:
        return False


def is_local(host):
    name = host.rstrip('.').lower()
    if name == 'localhost' or name.endswith('.localhost') or name.endswith('.local'):
        return True
    try:
        address = ipaddress.ip_address(name)
        return address.is_private or address.is_loopback or address.is_link_local
    except ValueError:
        return False


def read_exact(sock, count):
    data = b''
    while len(data) < count:
        part = sock.recv(count - len(data))
        if not part:
            raise OSError('Proxy connection closed')
        data += part
    return data


def connect_socks(proxy, host, port):
    sock = socket.create_connection((proxy[1], proxy[2]), timeout=15)
    try:
        sock.sendall(b'\x05\x01\x00')
        if read_exact(sock, 2) != b'\x05\x00':
            raise OSError('SOCKS authentication failed')
        try:
            address = ipaddress.ip_address(host)
            encoded = (b'\x01' if address.version == 4 else b'\x04') + address.packed
        except ValueError:
            name = host.encode('idna')
            if not 0 < len(name) <= 255:
                raise OSError('Invalid destination')
            encoded = b'\x03' + bytes([len(name)]) + name
        sock.sendall(b'\x05\x01\x00' + encoded + struct.pack('!H', port))
        head = read_exact(sock, 4)
        if head[:3] != b'\x05\x00\x00':
            raise OSError('SOCKS connection failed')
        size = {1: 4, 4: 16}.get(head[3])
        if head[3] == 3:
            size = read_exact(sock, 1)[0]
        if size is None:
            raise OSError('Invalid SOCKS reply')
        read_exact(sock, size + 2)
        return sock
    except Exception:
        sock.close()
        raise


def authority(host, port):
    return f'[{host}]:{port}' if ':' in host else f'{host}:{port}'


def tunnel(client, upstream):
    client.settimeout(None)
    upstream.settimeout(None)
    sockets = [client, upstream]
    while sockets:
        ready, _, _ = select.select(sockets, [], [], 300)
        if not ready:
            return
        for source in ready:
            data = source.recv(65536)
            if not data:
                return
            (upstream if source is client else client).sendall(data)


class Handler(socketserver.StreamRequestHandler):
    rbufsize = 0

    def handle(self):
        self.connection.settimeout(30)
        established = False
        try:
            line = self.rfile.readline(8193)
            if not line:
                return
            if len(line) > 8192:
                raise ValueError()
            method, target, version = line.decode('ascii').strip().split(' ', 2)
            if not version.startswith('HTTP/1.'):
                raise ValueError()
            headers = []
            total = 0
            while True:
                item = self.rfile.readline(8193)
                total += len(item)
                if not item or len(item) > 8192 or total > 65536:
                    raise ValueError()
                if item in (b'\r\n', b'\n'):
                    break
                if item[:1] in (b' ', b'\t') or b':' not in item:
                    raise ValueError()
                if item.split(b':', 1)[0].lower() not in (b'proxy-connection', b'proxy-authorization', b'connection'):
                    headers.append(item)
            is_connect = method == 'CONNECT'
            parsed = urlsplit(('//' if is_connect else '') + target)
            host = parsed.hostname
            port = parsed.port or (443 if is_connect else 80)
            if not host or parsed.username is not None or parsed.password is not None or (not is_connect and parsed.scheme != 'http'):
                raise ValueError()
            proxy = self.server.proxy
            local = is_local(host)
            if local:
                upstream = socket.create_connection((host, port), timeout=15)
            elif proxy[0] == 'socks5':
                upstream = connect_socks(proxy, host, port)
            else:
                upstream = socket.create_connection((proxy[1], proxy[2]), timeout=15)
            with upstream:
                if is_connect and not local and proxy[0] == 'http':
                    destination = authority(host, port).encode('ascii')
                    upstream.sendall(b'CONNECT ' + destination + b' HTTP/1.1\r\nHost: ' + destination + b'\r\n\r\n')
                    response = b''
                    while not response.endswith(b'\r\n\r\n') and len(response) < 65536:
                        response += read_exact(upstream, 1)
                    status = response.split(b'\r\n', 1)[0].split()
                    if len(status) < 2 or status[0] not in (b'HTTP/1.0', b'HTTP/1.1') or status[1] != b'200':
                        raise OSError('HTTP proxy connection failed')
                if is_connect:
                    self.connection.sendall(b'HTTP/1.1 200 Connection established\r\n\r\n')
                    established = True
                else:
                    path = (parsed.path or '/') + (('?' + parsed.query) if parsed.query else '')
                    forwarded = target if not local and proxy[0] == 'http' else path
                    upstream.sendall(f'{method} {forwarded} {version}\r\n'.encode('ascii') + b''.join(headers) + b'Connection: close\r\n\r\n')
                    established = True
                tunnel(self.connection, upstream)
        except (OSError, ValueError, UnicodeError):
            if not established:
                try:
                    self.connection.sendall(b'HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n')
                except OSError:
                    pass
            print('Outbound proxy connection failed', file=sys.stderr, flush=True)


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True

    def __init__(self, address, proxy):
        self.proxy = parse_proxy(proxy)
        super().__init__(address, Handler)


if __name__ == '__main__':
    try:
        port = int(sys.argv[2]) if len(sys.argv) > 2 else 18085
        with Server(('127.0.0.1', port), sys.argv[1]) as server:
            server.serve_forever()
    except (IndexError, ValueError, OSError):
        raise SystemExit('Outbound proxy could not start') from None
