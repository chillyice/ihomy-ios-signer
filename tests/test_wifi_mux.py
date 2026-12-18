"""Offline checks for WifiMux. No device, sockets, accounts or xtool required."""
import io
import ipaddress
import os
from pathlib import Path
import plistlib
import struct
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import WifiMux as mux


SERIAL = "01234567-AABBCCDD00000001"
OTHER = "01234567-AABBCCDD00000002"
V6 = ipaddress.IPv6Address("fe80::abcd").packed
V4 = ipaddress.IPv4Address("192.168.11.7")
ROUTE = f"{SERIAL} {V6.hex()} {V4}\n"
PORT = b"\xf2\x7e"
WIN_V6 = b"\x17\x00" + PORT + bytes(4) + V6 + bytes([4, 0, 0, 0])
LINUX_V4 = b"\x02\x00" + PORT + V4.packed + bytes(len(WIN_V6) - 8)


def device(serial=SERIAL, address=WIN_V6, connection="Network"):
    return {"MessageType": "Attached", "DeviceID": 3, "Properties": {
        "SerialNumber": serial, "ConnectionType": connection, "NetworkAddress": address,
    }}


def packet(obj, tag=1):
    body = plistlib.dumps(obj, fmt=plistlib.FMT_BINARY)
    return struct.pack("<IIII", 16 + len(body), 1, 8, tag) + body


class Stream:
    def __init__(self, data):
        self.incoming = io.BytesIO(data)
        self.sent = bytearray()

    def recv(self, count):
        # Simulate partial reads across headers and payloads.
        return self.incoming.read(min(7, count))

    def sendall(self, data):
        self.sent.extend(data)


class WifiMuxTests(unittest.TestCase):
    def setUp(self):
        self.routes = mux.read_routes([ROUTE])

    def test_routes(self):
        legacy = "a" * 40
        second = ipaddress.IPv6Address("fe80::1234").packed
        routes = mux.read_routes([ROUTE, f"{legacy} {second.hex()} 172.16.0.5"])
        self.assertEqual(routes[SERIAL.lower()], (V6, V4.packed))
        self.assertEqual(routes[legacy], (second, b"\xac\x10\x00\x05"))
        for bad in ([], [ROUTE, ROUTE.lower()], [ROUTE.replace(SERIAL, "bad")],
                    [ROUTE.replace(V6.hex(), "20010db8" + "0" * 24)],
                    [ROUTE.replace(V6.hex(), "fe80")], [ROUTE + "unexpected"]):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                mux.read_routes(bad)
        for ip in ("127.0.0.1", "172.32.0.2", "169.254.1.1", "224.0.0.1", "8.8.8.8", "::1"):
            with self.subTest(ip=ip), self.assertRaises(ValueError):
                mux.read_routes([ROUTE.replace(str(V4), ip)])

    def test_matching_requires_both_serial_and_address(self):
        entry = device(SERIAL.lower())
        self.assertTrue(mux.adjust(entry, self.routes))
        self.assertEqual(entry, device(SERIAL.lower(), LINUX_V4))
        for stale in (device(OTHER), device(""), device(address=WIN_V6[:-1]),
                      device(address=WIN_V6[:8] + bytes(16) + WIN_V6[24:])):
            with self.subTest(stale=stale):
                original = plistlib.dumps(stale)
                self.assertFalse(mux.adjust(stale, self.routes))
                self.assertEqual(plistlib.dumps(stale), original)

    def test_usb_and_ipv4_are_unchanged(self):
        for entry in (device(connection="USB"), device(OTHER, LINUX_V4[:16])):
            original = plistlib.dumps(entry)
            self.assertTrue(mux.adjust(entry, self.routes))
            self.assertEqual(plistlib.dumps(entry), original)

    def expect_frame(self, stream, tag, obj):
        header, data = mux.frame(stream)
        self.assertEqual(struct.unpack("<IIII", header), (16 + len(data), 1, 8, tag))
        self.assertEqual(plistlib.loads(data), obj)

    def test_list_devices(self):
        request = packet({"MessageType": "ListDevices"}, 72)
        usb, ipv4 = device(OTHER, connection="USB"), device(OTHER, LINUX_V4)
        client = Stream(request)
        remote = Stream(packet({"DeviceList": [usb, device(), device(OTHER), ipv4]}, 72))
        mux.forward(client, remote, self.routes)
        self.assertEqual(remote.sent, request)
        output = Stream(client.sent)
        self.expect_frame(output, 72, {"DeviceList": [usb, device(address=LINUX_V4), ipv4]})
        self.assertEqual(output.recv(1), b"")

    def test_listen_keeps_ack_and_detached(self):
        request = packet({"MessageType": "Listen"}, 22)
        ack = {"MessageType": "Result", "Number": 0}
        detached = {"MessageType": "Detached", "DeviceID": 3}
        client = Stream(request)
        remote = Stream(packet(ack, 22) + packet(device(OTHER), 0) +
                        packet(device(), 0) + packet(detached, 0))
        with self.assertRaises(EOFError):
            mux.forward(client, remote, self.routes)
        self.assertEqual(remote.sent, request)
        output = Stream(client.sent)
        for tag, obj in ((22, ack), (0, device(address=LINUX_V4)), (0, detached)):
            self.expect_frame(output, tag, obj)
        self.assertEqual(output.recv(1), b"")

    def test_non_discovery_is_byte_exact_both_ways(self):
        for method in ("Connect", "ReadBUID"):
            request = packet({"MessageType": method}, 9) + b"\x00\x01\xff\x10"
            response = packet({"DeviceList": [device()]}, 9) + b"\x04\x15\x00\x80"
            client, remote = Stream(request), Stream(response)
            reads = [([client], [], [])] + [([remote], [], [])] * (len(response) // 7 + 1)
            with patch.object(mux.select, "select", side_effect=reads + [([], [], [])]):
                mux.forward(client, remote, self.routes)
            self.assertEqual(remote.sent, request)
            self.assertEqual(client.sent, response)

    def test_invalid_framing(self):
        for size, version, kind in ((15, 1, 8), (4194305, 1, 8), (16, 0, 8), (16, 1, 1)):
            with self.assertRaises(ValueError):
                mux.frame(Stream(struct.pack("<IIII", size, version, kind, 0)))
        with self.assertRaises(EOFError):
            mux.frame(Stream(packet(device())[:-1]))

    def test_install_refuses_revocation_and_returns_exit_status(self):
        args = ["install", "--network", "--udid", SERIAL, "/tmp/ihomy.ipa"]
        with patch.object(mux.socketserver, "ThreadingTCPServer") as start, \
                patch.object(mux.threading, "Thread"), patch.object(mux.subprocess, "run") as run, \
                patch.dict(os.environ, {}), patch.object(sys, "stdin", io.StringIO(ROUTE)), \
                patch.object(sys, "argv", ["WifiMux.py", *args]):
            server = start.return_value.__enter__.return_value
            server.server_address = ("127.0.0.1", 32345)
            run.return_value.returncode = 9
            self.assertEqual(mux.main(), 9)
            start.assert_called_once_with(("127.0.0.1", 0), mux.Connection)
            self.assertEqual(server.routes, self.routes)
            self.assertEqual(os.environ["USBMUXD_SOCKET_ADDRESS"], "127.0.0.1:32345")
            run.assert_called_once_with(["/tmp/squashfs-root/AppRun", *args], input=b"no\n")


if __name__ == "__main__":
    unittest.main()
