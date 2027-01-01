"""Offline smoke test. Usage: python cli_smoke.py path/to/vplc.exe"""
import contextlib
import json
import socket
import subprocess
import sys



@contextlib.contextmanager
def launch(exe, *args, expected=0):
    with subprocess.Popen([*exe, *args], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as proc:
        try:
            ready = json.loads(proc.stdout.readline())
            assert ready["event"] == "ready" and ready["ok"], ready
            yield proc, ready["result"]
        finally:
            proc.stdin.close()
            assert proc.wait(timeout=5) == expected, proc.returncode


def call(proc, op, *, ok=True, **params):
    proc.stdin.write(json.dumps(dict(op=op, id="test", **params)) + "\n")
    proc.stdin.flush()
    reply = json.loads(proc.stdout.readline())
    assert reply["ok"] == ok and reply["id"] == "test", reply
    return reply.get("result")


def request(sock, packet):
    sock.sendall(packet)

    def take(n):
        data = bytearray()
        while len(data) < n:
            part = sock.recv(n-len(data))
            if not part:
                raise EOFError()
            data.extend(part)
        return bytes(data)
    head = take(9)
    assert head[:7] == bytes.fromhex("D00000FFFF0300")
    return head + take(int.from_bytes(head[7:9], "little"))


def test_diagnostics(exe):
    cpu = bytes.fromhex("500000FFFF03000600100001010000")
    for preset in ("q", "iqr-compat", "iqr"):
        with launch(exe, "serve", "--preset", preset, "--demo", "--port", "0") as (proc, state):
            def read(code, address, count, sub, extended):
                device = address.to_bytes(4 if extended else 3, "little")
                device += code.to_bytes(2 if extended else 1, "little")
                body = bytes.fromhex("10000104") + (sub+2*extended).to_bytes(2, "little")
                body += device + count.to_bytes(2, "little")
                frame = bytes.fromhex("500000FFFF0300") + len(body).to_bytes(2, "little") + body
                return request(sock,frame)[9:]
            with socket.create_connection(("127.0.0.1", state["port"]), timeout=3) as sock:
                name = request(sock,cpu)[11:27].strip()
                assert name == (b"Q06UDVCPU" if preset=="q" else b"R04CPU")
                ext = preset=="iqr"
                assert read(0xA9,0,1,0,ext)==bytes(4)
                assert read(0x91,400,1,1,ext)==bytes(3)
                call(proc,"set",values={"sd0":4660,"SD1":65535,"SM400":1,"SM402":1})
                assert read(0xA9,0,2,0,ext)==bytes.fromhex("00003412FFFF")
                assert read(0x91,400,3,1,ext)==bytes.fromhex("00001010")
                assert read(0x91,400,1,0,ext)==bytes.fromhex("51C0")
                assert read(0xA9,0,1,0,not ext)==bytes.fromhex("59C0")
                assert call(proc,"status")["writeRequests"]==0
        print("PASS",preset,"CPU, SD, SM, address format")
    with launch(exe,"stdio","--preset","iqr-compat",expected=1) as (proc,_):
        call(proc,"set",values={"SD16777215":1})
        call(proc,"get",address="SD16777215",count=2,ok=False)
        call(proc,"set",values={"SM16777216":1},ok=False)
        call(proc,"set",values={"SD0":999,"SM0":2},ok=False)
        assert call(proc,"get",address="SD0")["values"]==[0]


def test(exe):
    test_diagnostics(exe)
    for preset, address, position, frame, bits in [
        ("qd77ms4", 800, 123456, "500000FFFF0300130010000104800000006C0300AB00000100F80200", "1800009C0500"),
        ("rd77ms2", 2400, -123456, "500000FFFF030015001000010482000000AC090000AB0000000100F80200", "2000009C0100")
    ]:
        once = json.loads(subprocess.check_output([*exe, "inspect", "--preset", preset,
                          "--address", f"G{address}", "--count", "2"]))
        assert once["result"]["int32"] == position
        with launch(exe, "serve", "--servo-preset", preset, "--port", "0") as (proc, state):
            assert state["running"] and state["port"] and not state["writeEnabled"]
            with socket.create_connection(("127.0.0.1",state["port"]), timeout=3) as sock:
                for mode in ("on","off"):
                    assert call(proc,"mode",value=mode)["lampsOn"] == (mode=="on")
                    read = call(proc,"get",address=f"U1\\G{address+76}",count=2)
                    assert read["values"] == [0xA55A, 0x1003 if mode=="on" else 0]
                    buf = request(sock, bytes.fromhex(frame))
                    assert buf[9:] == bytes.fromhex("00005AA5" + ("0310" if mode=="on" else "0000"))
                    x = request(sock, bytes.fromhex("500000FFFF03000C00100001040100" + bits))
                    pattern = bytes.fromhex("100010" if preset == "qd77ms4" else "10")
                    assert x[11:] == (pattern if mode == "on" else bytes(len(pattern)))
                assert call(proc,"status")["writeRequests"] == 0
                denied = request(sock, bytes.fromhex("500000FFFF03000D001000011401001800009C010000"))
                assert denied[9:] == b"\x59\xc0"
                assert call(proc,"status")["writeRequests"] == 1
                assert "REJECT" in call(proc,"logs",limit=1)["lines"][0]
                call(proc,"fault",value="EndCode")
                assert request(sock,bytes.fromhex(frame))[9:] == b"\x51\x00"
            assert not call(proc,"stop")["running"]
        print("PASS",preset,"CLI + MC")
    with launch(exe,"stdio",expected=1) as (proc,state):
        assert not state["running"] and state["port"]==0
        call(proc,"set",values={"D100":42,"M1":1})
        call(proc,"set",values={"D100":43,"M1":2},ok=False)
        assert call(proc,"get",address="D100")["values"] == [42]
        call(proc,"clear")
        assert call(proc,"get",address="D100")["values"] == [0]
    with launch(exe,"stdio","--preset","rd77ms2",expected=1) as (proc,state):
        call(proc,"set",values={"X20":0},ok=False)
        call(proc,"get",address="G2499",count=2,ok=False)
        call(proc,"mode",value="on")
        assert call(proc,"get",address="X20")["values"]==[1]
    for args in [["--allow-writes"],["--transport","udp"],["--bind","0.0.0.0"],["--mode","wrong"]]:
        result=subprocess.run([*exe,"serve","--preset","qd77ms4",*args],input=b"",capture_output=True,timeout=5)
        assert result.returncode==2 and not json.loads(result.stdout)["ok"]
    print("PASS stdio, errors, read-only and option gates")
    with launch(exe,"serve","--port","0","--preset","qd77ms4","--duration-ms","10000") as (proc,state):
        assert call(proc,"status")["running"]
        assert call(proc,"mode",value="on")["lampsOn"]
        assert not call(proc,"stop")["running"]
    with launch(exe,"serve","--port","0","--duration-ms","200") as (proc,state):
        assert proc.wait(4) == 0
        assert json.loads(proc.stdout.readline())["reason"] == "duration"
    timed = subprocess.run([*exe,"serve","--port","0","--duration-ms","200"],
                           input=b"",capture_output=True,timeout=4,check=True)
    assert json.loads(timed.stdout.splitlines()[-1])["reason"] == "duration"
    with launch(exe,"stdio",expected=1) as (proc,state):
        proc.stdin.write("x"*100000 + "\n")
        proc.stdin.flush()
        assert json.loads(proc.stdout.readline())["error"] == "invalid_input"
        assert not call(proc,"status")["running"]
    print("PASS deadline, early stop, EOF and oversized command recovery")


if __name__ == "__main__":
    test(sys.argv[1:])
