"""Read the same simulated memory using both released command-line clients."""
import argparse
import json
from pathlib import Path
import subprocess


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def run(simulator, kotlin, dotnet_cli, dotnet="dotnet", java="java", faults=False):
    results = []
    with subprocess.Popen([str(simulator), "serve", "--port", "0", "--transport", "both",
                           "--duration-ms", "180000"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as server:
        def control(op=None, **parameters):
            if op:
                server.stdin.write(json.dumps(dict(op=op, id=op, **parameters)) + "\n")
                server.stdin.flush()
            reply = json.loads(server.stdout.readline())
            check(reply["ok"] and reply.get("id") == op, reply)
            return reply["result"]

        try:
            ready = control()
            check(ready["bind"] == "127.0.0.1" and not ready["writeEnabled"], ready)
            port = str(ready["port"])
            control("set", values={"D100":1234,"D101":65535,"M100":1,"W1F":88,"ZR16":99})
            for name, command in [
                ("Kotlin", [java, "-cp", str(kotlin / "lib" / "*"), "melsecmckotlin.cli.MainKt"]),
                (".NET", [dotnet, str(dotnet_cli)]),
            ]:
                def request(*args, exit_code=0):
                    proc = subprocess.run([*command, *args, "--ip", "127.0.0.1", "--port", port, "--json"],
                                          capture_output=True, text=True, encoding="utf-8", timeout=20)
                    check(proc.returncode == exit_code and len(proc.stdout.splitlines()) == 1,
                          (name, proc.returncode, proc.stdout, proc.stderr))
                    reply = json.loads(proc.stdout)
                    check(reply["ok"] == (exit_code == 0), reply)
                    return reply

                for transport, flags in [("tcp", []), ("udp", ["--udp"])]:
                    for device, index, radix, values, extra in [
                        ("D100",100,10,[1234,65535],["--count","2"]),
                        ("M100",100,10,[1],["--bit"]), ("W1F",31,16,[88],[]),
                        (("ZR10" if name=="Kotlin" else "ZR16"),16,16 if name=="Kotlin" else 10,[99],[]),
                    ]:
                        reply = request("read","--device",device,*flags,*extra)
                        check(reply == dict(ok=True,device=device,index=index,radix=radix,
                                            values=values,endCode="0000"), (name,reply))
                        results.append(dict(client=name, transport=transport, **reply))
                for invalid in [("write","--device","D100","--values","7"),
                                ("read","--device","D100","--count","0")]:
                    check(request(*invalid,exit_code=2)["error"]=="arguments", invalid)
                if faults:
                    for mode in ("Split","Delay","EndCode","Disconnect","Drop","None"):
                        control("fault", value=mode)
                        success = mode in ("None","Split","Delay")
                        reply = request("read","--device","D100",exit_code=0 if success else 1)
                        if success:
                            check(reply["values"]==[1234], reply)
                        elif mode=="EndCode":
                            check(reply["error"]=="end_code" and reply["endCode"]=="0051",reply)
                        else:
                            check(reply["endCode"] is None and reply["error"] in ("timeout","connection","protocol"),reply)
                        results.append(dict(client=name, fault=mode, result=reply))
            status = control("stop")
            check(not status["running"] and status["writeRequests"]==0 and server.wait(8)==0,status)
            return dict(ok=True, checks=len(results), writeRequests=0, results=results)
        finally:
            if server.poll() is None:
                server.stdin.close()
                try:
                    server.wait(5)
                except subprocess.TimeoutExpired:
                    server.kill()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("simulator",type=Path)
    parser.add_argument("kotlin",type=Path,help="Directory containing bin and lib")
    parser.add_argument("dotnet_cli",type=Path,help="Path to melsec-cli.dll")
    parser.add_argument("--dotnet",default="dotnet")
    parser.add_argument("--java",default="java")
    parser.add_argument("--faults",action="store_true")
    print(json.dumps(run(**vars(parser.parse_args()))))
