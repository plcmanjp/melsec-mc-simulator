"""Use a disposable output directory. No physical device or external host."""
import json
from pathlib import Path
import socket
import struct
import subprocess
import sys
import time
from cli_smoke import launch, call, request


def read(code, start, count=1, extended=False, bit=False):
    sub = int(bit) + 2 * extended
    device = start.to_bytes(4 if extended else 3, "little") + code.to_bytes(2 if extended else 1, "little")
    data = struct.pack("<HHH",16,0x401,sub) + device + struct.pack("<H",count)
    return bytes.fromhex("500000FFFF0300") + struct.pack("<H",len(data)) + data


def error(frame, code):
    return struct.pack("<H",code) + frame[2:7] + frame[11:15]


def test(scratch, exe):
    scratch.mkdir()
    path = scratch / "rules.json"
    def profile(data):
        path.write_text(json.dumps(data), encoding="utf8")
        return ["serve","--port","0","--rules",str(path)]
    first = {"address":"SD0","count":1}
    bound = {"address":"ZR63","count":2}
    for data in [{}, {"allow":[]},{"allow":[first,first]}, {"allow":[{**first,"count":0}]},
                 {"zrWords":-1},{"zrWords":16777217},{"x":0},
                 {"faults":[{**first,"value":"EndCode","code":"0000"}]},
                 {"allow":[first],"faults":[{**bound,"value":"Drop"}]}]:
        result=subprocess.run([*exe,*profile(data)],input=b"",capture_output=True,timeout=4)
        assert result.returncode==2 and not json.loads(result.stdout)["ok"],data
    for extra in [["--transport","udp"],["--allow-writes"],["--preset","qd77ms4"]]:
        result=subprocess.run([*exe,*profile({"allow":[first]}),*extra],input=b"",capture_output=True,timeout=4)
        assert result.returncode==2
    print("PASS invalid profiles and incompatible flags")
    for preset in ("q","iqr-compat","iqr"):
        ext=preset=="iqr"
        sd=read(0xa9,0,extended=ext)
        zr=lambda index,count=1: read(0xb0,index,count,ext)
        bit=read(0x90,10,1,ext,True)
        rules={"allow":[first,bound,{"address":"ZR63","count":1},{"address":"M10","count":1}],
               "zrWords":64,"faults":[{"address":"M10","count":1,"value":"EndCode","code":"C059"}]}
        with launch(exe,*profile(rules),"--preset",preset) as (p,status):
            assert status["rules"] and not status["writeEnabled"]
            with socket.create_connection(("127.0.0.1",status["port"]),timeout=3) as s:
                assert request(s,sd)[9:]==bytes(4)
                assert call(p,"set",values={"ZR63":65535})["phase"]==1
                assert request(s,zr(63))[9:]==bytes.fromhex("0000FFFF")
                for frame,code in [(zr(63,2),0xc056),(bit,0xc059),(zr(62),0xc059),
                                   (bytes.fromhex("500000FFFF03000600100001010000"),0xc059)]:
                    assert request(s,frame)[9:]==error(frame,code)
            for _ in range(100):
                log=call(p,"trace",after=1,limit=5)
                if log["last"]==6: break
                time.sleep(.01)
            assert [e["reason"] for e in log["entries"]]==["read","zr_limit","injected","denied","denied"]
            assert log["entries"][0]["phase"]==1 and not log["lost"]
            assert call(p,"status")["writeRequests"]==0
        print("PASS",preset,"exact reads, boundary, error details and trace")
    for mode in ("Disconnect","Drop","Delay","BadLength","Split"):
        rule={**bound,"value":mode}
        if mode=="Delay": rule["delayMs"]=90
        with launch(exe,*profile({"faults":[rule]})) as (p,status):
            with socket.create_connection(("127.0.0.1",status["port"]),timeout=3) as s:
                assert request(s,read(0xa9,0))[9:]==bytes(4)
                start=time.monotonic()
                s.sendall(read(0xb0,63,2))
                if mode=="Drop":
                    s.settimeout(.2)
                    try: s.recv(1)
                    except socket.timeout: pass
                    else: raise AssertionError(mode)
                    s.settimeout(3)
                    assert request(s,read(0xa9,0))[9:]==bytes(4)
                elif mode=="Disconnect":
                    assert s.recv(1)==b""
                else:
                    with s.makefile("rb") as f: reply=f.read(15)
                    assert len(reply)==15 and reply[7]==(7 if mode=="BadLength" else 6)
                    if mode=="Delay":
                        assert time.monotonic()-start>=.07
                        for _ in range(100):
                            tail=call(p,"logs",limit=1)["lines"]
                            if tail and " Delay " in tail[0]: break
                            time.sleep(.01)
                        assert float(tail[0].split(" Delay ")[1].split()[0].replace(",", "."))>=70
    print("PASS selective transport faults")
    with launch(exe,*profile({"zrWords":0})) as (p,status):
        with socket.create_connection(("127.0.0.1",status["port"]),timeout=3) as s:
            frame=read(0xb0,0)
            for _ in range(1026):
                assert request(s,frame)[9:]==error(frame,0xc056)
        for _ in range(100):
            log=call(p,"trace",limit=1)
            if log["last"]==1026: break
            time.sleep(.01)
        assert log["lost"]==2 and log["entries"][0]["sequence"]==3
    print("PASS zero capacity and trace eviction")


if __name__=="__main__":
    test(Path(sys.argv[1]),sys.argv[2:])
