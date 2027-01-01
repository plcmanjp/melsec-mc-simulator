# Interoperability

Run `dotnet build tests -c Release` in each checkout. With Python 3.10 or newer, run from this project:

```sh
python -B tests/interoperability.py artifacts/bin/Checks/release/Checks.dll ../melsec-mc-dotnet/artifacts/bin/Checks/release/Checks.dll
```

Pass the explicit DLL paths if using custom artifact directories. These tests use loopback and ephemeral ports. The server fixture accepts test instructions on its command line and shuts down on stdin EOF. It does not change firewall rules or contact devices.
