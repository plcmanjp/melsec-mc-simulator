"""Run a bounded JSON Lines session using only the Python standard library."""
import json
from pathlib import Path
import subprocess
import sys


def receive(child):
    line = child.stdout.readline()
    if not line:
        raise RuntimeError("vplc closed stdout")
    reply = json.loads(line)
    if not reply.get("ok"):
        raise RuntimeError(reply)
    return reply


def request(child, seq, op, **args):
    child.stdin.write(json.dumps({"id": seq, "op": op, **args}) + "\n")
    child.stdin.flush()
    reply = receive(child)
    if reply.get("id") != seq:
        raise RuntimeError(reply)
    return reply["result"]


def main():
    exe = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else Path(__file__).resolve().parents[1] / "vplc.exe"
    with subprocess.Popen([str(exe), "serve", "--preset", "rd77ms2", "--port", "0",
                           "--duration-ms", "15000"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as child:
        try:
            ready = receive(child)
            if ready.get("event") != "ready" or ready.get("protocol") != 1:
                raise RuntimeError(ready)
            # Pass this endpoint to the MC client under test.
            port = ready["result"]["port"]
            request(child, 1, "mode", value="on")
            position = request(child, 2, "get", address="G2400", count=2)["int32"]
            busy = request(child, 3, "get", address="X20")["values"][0]
            request(child, 4, "mode", value="off")
            idle = request(child, 5, "get", address="X20")["values"][0]
            final = request(child, 6, "stop")
            if (position, busy, idle) != (-123456, 1, 0) or final["running"] or child.wait(5):
                raise RuntimeError("Unexpected simulator state")
            print(json.dumps(dict(ok=True, port=port, position=position, busy=busy, idle=idle)))
        finally:
            if child.poll() is None:
                child.kill()
                child.wait(5)


if __name__ == "__main__":
    main()
