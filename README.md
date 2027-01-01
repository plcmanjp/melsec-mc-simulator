# MELSEC MC Simulator

[한국어 사용 안내](README.ko.md)

Develop and verify PLC clients on Windows x64 without connecting equipment. Test MC 3E and 4E (Binary and ASCII) and Modbus TCP against process-local virtual memory. The simulator has a Korean desktop interface. It does not forward requests to hardware, execute ladder programs or persist state automatically.

Try [the coil example](examples/logic.json) with `vplc run --file examples/logic.json` or select **조건 코일 예제** in the scenario editor. A `coil` binds an M or Y output to bit contacts (`!`, `&`, `|` in precedence order). An optional `block` overrides the condition and resets the on-delay. Only `scan` advances virtual milliseconds. Changing inputs with `set` reevaluates all coils immediately. Outputs cannot be used as inputs or set directly. Use `clear` to remove the bindings and reset memory.

Download the [Windows x64 ZIP and checksum](https://github.com/plcmanjp/melsec-mc-simulator/releases/latest) and extract the full archive. The portable ZIP includes `MelsecSimulator.exe` and `vplc.exe`. They share the protocol engine and presets. Each process owns an independent session. Use [the CLI](CLI.md) for JSON Lines control from an agent or test harness.

```powershell
.\vplc.exe inspect --preset rd77ms2 --address G2400 --count 2
.\vplc.exe serve --preset qd77ms4 --port 0
```

The first command returns -123456 in `result.int32` without opening a socket. The second emits a ready event with an assigned loopback TCP port. Send `{"op":"stop"}` on stdin to exit. From source use `dotnet run --project src/Cli --` followed by the same arguments.

Run `vplc.exe run --file examples/monitor.json` to exercise value changes, injected errors and recovery. The command starts an isolated loopback TCP server, makes real MC reads, prints one JSON report and exits. See [scenario instructions](CLI.md) and [the servo example](examples/servo.json).

## Inspect and replay

The memory monitor displays bits, signed and unsigned 16/32-bit integers, low-word-first floats and ASCII strings. A periodic scenario plots the most recent 60 values. Stop the server and periodic scenario to save an MC memory project. This includes explicitly assigned values, watched addresses, the selected display format, series and demo setting. Modbus data and network permissions are excluded.

The **프레임 분석** tab retains the last 1,024 requests. Select a row to inspect request and response bytes. Save a JSON capture before restarting the server. Load it to replay the timeline or step through individual frames offline. No replay traffic is sent. Captures contain raw payloads.

![Frame inspector with three synthetic requests](docs/frames.png)

To compare the released clients, extract the [Kotlin CLI](https://github.com/plcmanjp/melsec-mc-kotlin/releases/tag/v0.3.0) and [.NET CLI](https://github.com/plcmanjp/melsec-mc-dotnet/releases/tag/v0.2.0) ZIPs. Use Python 3.10+, Java 17+ and the .NET 10 runtime. The example runs 28 checks against an ephemeral loopback server, including delays, split replies, dropped responses and recovery.

```powershell
python -B examples/clients.py ./vplc.exe ./melsec-cli-0.3.0 ./dotnet/melsec-cli.dll --faults
```

## Modbus TCP in one minute

Open **시험 시나리오**, choose **Modbus 예제** and click **시나리오 실행**. The seven checks cover coils, discrete inputs, holding registers and input registers. The scenario injects exception 04 for a coil, confirms the other areas still respond and restores normal reads.

![Modbus TCP scenario with seven matching checks](docs/modbus.png)

```powershell
.\vplc.exe run --file examples/modbus.json
.\vplc.exe serve --protocol modbus-tcp --unit 1 --port 0
```

The second command starts a separate server. Read the port from the ready event and send `{"op":"set","values":{"holding:0":4660,"coil:10":1}}` on stdin. Connect a client to 127.0.0.1 and read holding register 0 with FC03. The returned word is 0x1234. Modbus sessions use zero-based addresses, Unit IDs 1 through 247 and read-only loopback TCP by default. Send `{"op":"stop"}` to exit.

To let a client update simulated coils and holding registers, enable **TCP 가상 메모리 쓰기 허용** before starting the server or add `--allow-writes` to `serve`. FC05, FC06, FC15 and FC16 affect only virtual memory. Changing the protocol or connection scope and stopping the GUI server clear the checkbox. For one client on an isolated private LAN, use a private local IPv4 with `--bind`, a different private IPv4 with `--peer` and a nonzero port. LAN access does not enable writes. There is no authentication or encryption.

## MC quick start

1. Extract the complete portable archive and launch `MelsecSimulator.exe`. For a source build use .NET 10 on Windows and run `dotnet run --project src/Desktop`.
2. Leave the defaults at loopback, port 5007, Q and TCP. Enable **호환 데모 자동값** and select **서버 시작**.
3. Connect a 3E Binary client to `127.0.0.1:5007`. Read six words at D0 for a string, D100 for a counter or five bits at M100. Use **서버 중지** to stop listening.
4. For an Android test with USB reverse forwarding, map TCP 5007 on the device to TCP 5007 on the PC. Only one server can own the same endpoint. For LAN mode select a private PC IPv4 and a single allowed peer on a trusted test network. Use TCP. No authentication or encryption is provided. The app does not change firewall settings.

## Scenario editor

Open **시험 시나리오** and choose **통신 진단 예제** for a [six-check diagnostic](examples/diagnostics.json). Use **단계 추가** to add steps, **단계 적용** to apply a row, and **복제**, **위로** or **아래로** to duplicate or reorder it. Switch between **표 편집** and **JSON** to edit the same scenario. Validate without a listener, run or cancel an isolated loopback test, inspect expected and observed responses, and export a JSON report. The editor and CLI share validation and execution. The live server and its memory stay independent.

## Repeatable client tests

Use `vplc.exe serve --preset iqr-compat --port 0 --rules examples/reads.json` for read-only loopback TCP. The example permits four exact reads, simulates a 64-word ZR boundary and injects an error on M10. Send `{"op":"trace","after":0}` over stdin for complete frames and connection IDs. [CLI details](CLI.md) cover limits and paging. A [read-only .NET client](https://github.com/plcmanjp/melsec-mc-dotnet) is available separately.

## MC supported subset

| Area | Implementation |
|---|---|
| Format | Direct route, 3E/4E TCP and UDP, Q and Q-compatible iQ-R in Binary/ASCII, extended iQ-R devices in Binary |
| Commands | CPU model read, batch word and bit reads, optional TCP virtual writes |
| Devices | D, ZR, W, SD words and M, L, X, Y, B, SM bits |
| Limits | 16 TCP sessions, 960 TCP words, 720 local UDP words, 3584 bits per request |
| Faults | Delay, drop, TCP disconnect, TCP split, bad length and error response for reads |
| Data | Up to 262144 explicitly set cells. Export the watch list separately. |

Use `iqr-compat` for an R04CPU identity with Q-format 24-bit addresses. `iqr` uses extended 32-bit addressing. SD and SM are decimal, user-controlled cells that start at zero even in demo mode. CPU diagnostics and clock flags are not generated.

TCP writes are opt-in for general presets. UDP is loopback read only. Changes affect the simulator's memory and are lost on exit. Demo values are overridden by an explicit value at that address. ASCII Q-format devices use two code characters (space or * padding) and six address digits. ZR is hexadecimal on ASCII frames and decimal in local memory commands. 4E replies echo the request serial number.

Use local set or the memory monitor to seed independent module buffers such as `U1\G800` or `UA\G800`. The module index is hexadecimal and the word index decimal. Modules accept read commands 0401/0080 or 0401/0082 in Binary and ASCII. Run `vplc.exe run --file examples/module.json` to check isolation. Module reads are unavailable in restricted read-rule sessions.

For read-only servo monitoring, select QD77MS4 (U1 G800 to G899) or RD77MS2 (U1 G2400 to G2499). Each simulates one axis with synthetic values over TCP. Ordinary X reads use Q-format addresses for both presets. Module reads use 0401 with subcommand 0080 or 0082 respectively. Lamps can be fixed on, fixed off or toggled every two seconds. No actual movement is simulated.

## Development

Test the extracted CLI with `python tests/cli_smoke.py path/to/vplc.exe`. Run `python examples/agent.py` from the extracted directory to try a loopback session.

Run `dotnet run --project tests`. For a local portable build on Windows use `powershell -NoProfile -File package.ps1` with a .NET 10 SDK. The script produces a new self-contained archive in dist. Review license files before distribution.

[Development notes](CONTRIBUTING.md) | [Apache-2.0](LICENSE)
