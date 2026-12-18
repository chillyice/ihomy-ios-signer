"""Per-run network address adapter for xtool 1.25 in Docker Desktop.

Only discovery frames are adjusted. Apple pairing, TLS, and the original
lockdown client remain in charge of trust. Nothing is published on the host.
"""
import ipaddress
import os
import plistlib
import re
import select
import socket
import socketserver
import struct
import subprocess
import sys
import threading

HEADER = struct.Struct("<IIII")
PRIVATE = tuple(map(ipaddress.ip_network, ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")))


def read_routes(lines):
    routes = {}
    for line in lines:
        serial, v6, v4 = line.split()
        serial = serial.lower()
        if not re.fullmatch(r"[a-f0-9]{8}-[a-f0-9]{16}|[a-f0-9]{40}", serial) or serial in routes:
            raise ValueError()
        source = ipaddress.IPv6Address(bytes.fromhex(v6))
        dest = ipaddress.IPv4Address(v4)
        if not source.is_link_local or not any(dest in net for net in PRIVATE):
            raise ValueError()
        routes[serial] = (source.packed, dest.packed)
    if not routes:
        raise ValueError()
    return routes


def adjust(entry, routes):
    props = entry.get("Properties", {})
    if props.get("ConnectionType") != "Network":
        return True
    addr = props.get("NetworkAddress", b"")
    if addr[:2] != b"\x17\x00":  # Windows AF_INET6
        return True
    route = routes.get(props.get("SerialNumber", "").lower())
    if not route or len(addr) < 28 or addr[8:24] != route[0]:
        # An inaccessible link-local peer can abort the entire xtool listing.
        return False
    # In the pinned Linux build libusbmuxd copies sockaddr bytes as-is.
    props["NetworkAddress"] = b"\x02\x00" + addr[2:4] + route[1] + bytes(len(addr) - 8)
    return True


def exact(sock, count):
    data = bytearray()
    while len(data) < count:
        block = sock.recv(count - len(data))
        if not block:
            raise EOFError()
        data.extend(block)
    return bytes(data)


def frame(sock):
    header = exact(sock, HEADER.size)
    size, version, kind, tag = HEADER.unpack(header)
    if not HEADER.size <= size <= 4 * 1024 * 1024 or (version, kind) != (1, 8):
        raise ValueError()
    return header, exact(sock, size - HEADER.size)


def relay(a, b):
    # Other mux operations pass through verbatim. No logging or disk writes.
    while True:
        ready, _, _ = select.select([a, b], [], [], 310)
        if not ready:
            return
        for src in ready:
            data = src.recv(65536)
            if not data:
                return
            (b if src is a else a).sendall(data)


def forward(client, upstream, routes):
    header, data = frame(client)
    mode = plistlib.loads(data).get("MessageType")
    upstream.sendall(header + data)
    if mode not in ("ListDevices", "Listen"):
        return relay(client, upstream)
    while True:
        header, data = frame(upstream)
        obj = plistlib.loads(data)
        if "DeviceList" in obj:
            obj["DeviceList"] = [d for d in obj["DeviceList"] if adjust(d, routes)]
        elif obj.get("MessageType") == "Attached" and not adjust(obj, routes):
            continue
        data = plistlib.dumps(obj)
        client.sendall(struct.pack("<I", len(data) + HEADER.size) + header[4:] + data)
        if mode != "Listen":
            return


class Connection(socketserver.BaseRequestHandler):
    def handle(self):
        try:
            self.request.settimeout(15)
            with socket.create_connection(("host.docker.internal", 27015), timeout=8) as upstream:
                upstream.settimeout(None)
                forward(self.request, upstream, self.server.routes)
        except (EOFError, OSError, ValueError, TypeError, plistlib.InvalidFileException):
            return


def main():
    routes = read_routes(sys.stdin)
    with socketserver.ThreadingTCPServer(("127.0.0.1", 0), Connection) as mux:
        mux.daemon_threads = True
        mux.routes = routes
        os.environ["USBMUXD_SOCKET_ADDRESS"] = "127.0.0.1:%d" % mux.server_address[1]
        threading.Thread(target=mux.serve_forever, daemon=True).start()
        result = subprocess.run(["/tmp/squashfs-root/AppRun", *sys.argv[1:]], input=b"no\n")
        return result.returncode


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError):
        sys.exit(86)
