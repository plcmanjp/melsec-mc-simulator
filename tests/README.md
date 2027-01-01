# Interoperability

Run `dotnet build tests -c Release` in each checkout. With Python 3.10 or newer, run from this project:

```sh
python -B tests/interoperability.py artifacts/bin/Checks/release/Checks.dll ../melsec-mc-dotnet/artifacts/bin/Checks/release/Checks.dll
```

Pass the explicit DLL paths if using custom artifact directories. These tests use loopback and ephemeral ports. The server fixture accepts test instructions on its command line and shuts down on stdin EOF. It does not change firewall rules or contact devices.

For read rules, supply a new scratch directory outside the checkout and the executable path. Run `python -B tests/rules_smoke.py <new-directory> <path-to-vplc.exe>`. The test uses loopback connections only.

Run `python -B tests/modbus_smoke.py <path-to-vplc.exe>` to exercise Modbus TCP headers, read limits, default write rejection, opt-in FC05/06/15/16 readback, malformed write atomicity, isolation, exceptions and recovery.

Run `python -B tests/wire_smoke.py <path-to-vplc.exe>` for 3E and 4E TCP/UDP fixtures, serial echo, word and bit packing, default write denial, opt-in virtual writes, malformed packets and module buffers. The test starts only private loopback sessions.

The release job extracts the simulator archive, verifies the SHA-256 of pinned Kotlin and .NET client ZIPs and runs `examples/clients.py` with `--faults`. To update a client, change its version, archive name, extracted path and reviewed digest together. The separate .NET interop suite above additionally tests extended iQ-R and cancellation.
