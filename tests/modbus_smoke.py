"""Exercise Modbus TCP framing against an isolated local CLI process."""
import json
from pathlib import Path
import socket
import struct
import subprocess
import sys
import time

from cli_smoke import call, launch


def frame(fc, start=0, count=1, tid=0x1234):
    return struct.pack(">HHHBBHH", tid, 0, 6, 17, fc, start, count)


def take(sock, count):
    data = bytearray()
    while len(data) < count:
        part = sock.recv(count - len(data))
        if not part:
            raise EOFError()
        data.extend(part)
    return bytes(data)


def receive(sock, tid=0x1234):
    tx, protocol, length, unit = struct.unpack(">HHHB", take(sock, 7))
    assert (tx, protocol, unit) == (tid, 0, 17)
    assert 2 <= length <= 254
    return take(sock, length - 1)


def read(sock, fc, start=0, count=1):
    sock.sendall(frame(fc, start, count))
    return receive(sock)


def run(exe):
    args = ["serve", "--protocol", "modbus-tcp", "--port", "0"]
    for extra in [["--unit","0"],["--unit","248"],["--peer","10.0.0.2"],["--bind","10.0.0.1","--allow-writes"],["--transport","both"],
                  ["--preset","q"],["--demo"],["--rules","unused"],["--bind","192.0.2.2"]]:
        result = subprocess.run([*exe,*args,*extra],input=b"",capture_output=True,timeout=5)
        assert result.returncode == 2 and not json.loads(result.stdout)["ok"], extra

    with launch(exe, *args, "--unit", "17", expected=1) as (p, state):
        assert state["wireProtocol"] == "modbus-tcp" and state["unit"] == 17
        assert not state["writeEnabled"] and not state["udp"] and state["bind"] == "127.0.0.1"

        def connect():
            return socket.create_connection(("127.0.0.1", state["port"]), timeout=4)

        call(p, "set", values={"coil:0":1,"coil:8":1,"discrete:0":0,"holding:0":4660,"input:0":65535})
        for bad in [{"holding:0":0,"coil:0":2},{"holding:0":0,"HOLDING:00":9},{"D100":1}]:
            call(p, "set", ok=False, values=bad)
        call(p, "failCoil", address="input:0", ok=False)
        call(p, "fault", value="Delay", ok=False)
        with connect() as a, connect() as b:
            first = frame(1, count=9, tid=65535)
            a.sendall(first[:4])
            assert read(b, 4) == bytes.fromhex("0402FFFF")
            a.sendall(first[4:] + frame(3, tid=0))
            assert receive(a, 65535) == bytes.fromhex("01020101")
            assert receive(a, 0) == bytes.fromhex("03021234")
            assert read(b, 2) == bytes.fromhex("020100")
            for fc in range(1,5):
                limit = 2000 if fc<=2 else 125
                assert read(a, fc, 65535, 1)[0] == fc
                first = {1:b"\x01\x01", 2:b"\x00\x00", 3:b"\x12\x34", 4:b"\xff\xff"}[fc]
                assert read(a, fc, 0, limit) == bytes((fc,250)) + first + bytes(248)
                for count in (0,limit+1):
                    assert read(a, fc, 0, count) == bytes((fc|128,3))
                assert read(a, fc, 65535, 2) == bytes((fc|128,2))
            # Valid write PDUs. A successful write to address zero would change the seeded value.
            for pdu in ("0500000000", "060000ABCD", "0F000000010100", "100000000102ABCD",
                        "150906000100000001ABCD", "1600000000ABCD", "17000000010000000102ABCD"):
                payload = bytes.fromhex(pdu)
                a.sendall(struct.pack(">HHHB",0x1234,0,len(payload)+1,17)+payload)
                assert receive(a) == bytes((payload[0]|128,1))
                assert read(a,1) == bytes.fromhex("010101")
                assert read(a,3) == bytes.fromhex("03021234")
            assert read(a,43) == bytes((43|128,1))
            assert read(a,3) == bytes.fromhex("03021234")
            call(p, "failCoil", address="coil:10")
            assert read(a, 1, 8, 2) == bytes.fromhex("010101")
            assert read(b, 1, 8, 3) == bytes.fromhex("8104")
            assert read(a, 1, 10, 1) == bytes.fromhex("8104")
            for fc in (2,3,4):
                assert read(a, fc, 8, 3)[0] == fc
            call(p, "failCoil", address="")
            assert read(a, 1, 8, 3) == bytes.fromhex("010101")
            call(p, "clear")
            assert read(b, 3) == bytes.fromhex("03020000")
        for pid,length,unit in [(1,6,17),(0,1,17),(0,255,17),(0,6,18)]:
            with connect() as s:
                s.sendall(struct.pack(">HHHB",1,pid,length,unit))
                assert s.recv(1) == b""
        for _ in range(100):
            if not call(p,"status")["clients"]:
                break
            time.sleep(.01)
        log = call(p, "trace", limit=100)
        assert not log["lost"] and len([e for e in log["entries"] if e["reason"]=="invalid_header"]) == 4
        assert {e["phase"] for e in log["entries"]} == {1,2,3,4}
        assert call(p,"stop")["writeRequests"] == 7
    print("PASS FC01-04, bounds, write denial, MBAP, phase, two clients and recovery")

    with launch(exe, *args, "--unit", "17", "--allow-writes", expected=0) as (p, state):
        assert state["writeEnabled"] and state["bind"] == "127.0.0.1" and state["allowedPeer"] is None
        with socket.create_connection(("127.0.0.1", state["port"]), timeout=4) as a:
            def send(pdu):
                a.sendall(struct.pack(">HHHB",0x1234,0,len(pdu)+1,17)+pdu)
                return receive(a)

            for index, text in enumerate(("05FFFFFF00", "05FFFF0000", "06FFFFABCD",
                                         "0F00030009028101", "1000100002041234FFFF"), 1):
                data = bytes.fromhex(text)
                assert send(data) == data[:5]
                assert call(p,"status")["phase"] == index
                if index <= 2:
                    assert read(a,1,65535) == bytes([1,1,2-index])
            assert read(a,3,65535) == bytes.fromhex("0302ABCD")
            assert read(a,1,3,9) == bytes.fromhex("01028101")
            assert read(a,3,16,2) == bytes.fromhex("03041234FFFF")
            assert read(a,2,3,9) == bytes.fromhex("02020000")
            assert read(a,4,16,2) == bytes.fromhex("040400000000")
            for fc, quantity in [(15,1968),(16,123)]:
                data = struct.pack(">BHHB",fc,100,quantity,246) + bytes([0xA5])*246
                assert send(data) == data[:5]
                assert read(a,1 if fc==15 else 3,100,quantity)[1:] == data[5:]
            before = call(p,"status")
            assert before["errors"] == 0 and before["phase"] == before["writeRequests"] == 7
            bad = [(3,"05"),(3,"0500030001"),(3,"06FFFF123401"),(3,"1000100002040000"),
                   (3,"0F0003000101FE"),(3,"0F00030009010001"),(3,"100010000000"),
                   (3,"0F000307B100"),(3,"100010007C00"),(2,"10FFFF000204DEADBEEF"),
                   (2,"0FFFFF00020103"),(1,"1600100000FFFF"),(1,"170010000100100001020000")]
            for code, text in bad:
                data = bytes.fromhex(text)
                assert send(data) == bytes((data[0]|128,code)), text
            assert read(a,3,65535) == bytes.fromhex("0302ABCD")
            assert read(a,1,65535) == bytes.fromhex("010100")
            assert read(a,1,3,9) == bytes.fromhex("01028101")
            assert read(a,3,16,2) == bytes.fromhex("03041234FFFF")
            after = call(p,"status")
            assert after["phase"] == 7 and after["errors"] == len(bad)
            assert after["writeRequests"] == 7 + len(bad)
        call(p,"stop")
    print("PASS opt-in FC05/06/15/16 echo, readback, limits and atomic rejection")

    case = Path(__file__).resolve().parents[1] / "examples/modbus.json"
    result = subprocess.run([*exe,"run","--file",str(case)],capture_output=True,check=True,timeout=10)
    report = json.loads(result.stdout)
    assert report["checks"]==report["passed"]==7 and report["status"]["writeRequests"]==0
    print("PASS Modbus scenario")


if __name__ == "__main__":
    run(sys.argv[1:])
