# MELSEC MC Simulator

[한국어 사용 안내](README.ko.md)

A Windows x64 virtual MC 3E Binary server with a Korean desktop interface. Test client software without connecting equipment. A process-local memory map answers requests. There is no forwarding to hardware, ladder execution or persistent device store.

## Quick start

1. Extract the complete portable archive and launch `MelsecSimulator.exe`. For a source build use .NET 10 on Windows and run `dotnet run --project src/Desktop`.
2. Leave the defaults at loopback, port 5007, Q and TCP. Enable **호환 데모 자동값** and select **서버 시작**.
3. Connect a 3E Binary client to `127.0.0.1:5007`. Read six words at D0 for a string, D100 for a counter or five bits at M100. Use **서버 중지** to stop listening.
4. For an Android test with USB reverse forwarding, map TCP 5007 on the device to TCP 5007 on the PC. Only one server can own the same endpoint. For LAN mode select a private PC IPv4 and a single allowed peer on a trusted test network. Use TCP. No authentication or encryption is provided. The app does not change firewall settings.

## Supported subset

| Area | Implementation |
|---|---|
| Format | Direct route, Q or extended iQ-R, 3E Binary |
| Commands | CPU model read, batch word and bit reads, optional TCP virtual writes |
| Devices | D, ZR, W words and M, L, X, Y, B bits |
| Limits | 16 TCP sessions, 960 TCP words, 720 local UDP words, 3584 bits per request |
| Faults | Delay, drop, TCP disconnect, TCP split, bad length and error response for reads |
| Data | Up to 262144 explicitly set cells. Export the watch list separately. |

TCP writes are opt-in. UDP is loopback read only. Changes affect the simulator's memory and are lost on exit. Demo values are overridden by an explicit value at that address. No servo module buffers, ASCII, 4E or real CPU behavior are emulated.

## Development

Run `dotnet run --project tests`. For a local portable build on Windows use `powershell -NoProfile -File package.ps1` with a .NET 10 SDK. The script produces a new self-contained archive in dist. Review license files before distribution.

[Development notes](CONTRIBUTING.md) | [Apache-2.0](LICENSE)
