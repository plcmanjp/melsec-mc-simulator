"""Exercise a separately built .NET client against isolated loopback servers."""
import argparse
import contextlib
from pathlib import Path
import subprocess


@contextlib.contextmanager
def server(dotnet, assembly, series, mode):
    cmd = [dotnet, assembly, "--serve", series, mode]
    with subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as process:
        try:
            yield str(int(process.stdout.readline()))
        finally:
            process.communicate("\n", timeout=5)
            if process.returncode:
                raise RuntimeError("Simulator failed")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("simulator", type=Path, help="Simulator Checks.dll")
    parser.add_argument("client", type=Path, help="Client Checks.dll")
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    for series in ["Q", "R"]:
        for protocol in ["Tcp", "Udp"]:
            modes = ["None", "Delay", "Cancel", "Drop", "EndCode", "BadLength"]
            if protocol == "Tcp":
                modes += ["Split", "Disconnect"]
            for mode in modes:
                fault = "Delay" if mode == "Cancel" else mode
                with server(args.dotnet, args.simulator, series, fault) as port:
                    result = subprocess.run(
                        [args.dotnet, args.client, port, series, protocol, mode],
                        capture_output=True, timeout=10, text=True, errors="replace"
                    )
                    if result.returncode or "PASS" not in result.stdout:
                        raise RuntimeError((series, protocol, mode, result.stdout, result.stderr))
                    print("PASS", series, protocol, mode, flush=True)


if __name__ == "__main__":
    main()
