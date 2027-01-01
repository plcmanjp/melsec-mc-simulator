# vplc 에이전트 사용법

압축을 푼 폴더에서 실행합니다. 한 프로세스가 한 세션을 소유합니다. 다른 프로세스나 이미 열린 데스크톱 앱의 상태를 변경하지 않습니다.

```powershell
.\vplc.exe --help
.\vplc.exe inspect --preset rd77ms2 --address G2400 --count 2
.\vplc.exe serve --preset qd77ms4 --port 0 --duration-ms 60000
```

- `--help`는 명령, 옵션, 프리셋, 프로토콜 버전을 JSON으로 반환합니다.
- `inspect`는 소켓을 열지 않고 초기값을 한 번 읽습니다. 위 예제의 `result.values`는 `[7616,65534]`, `result.int32`는 `-123456`입니다. 2개를 읽으면 첫 값을 하위 워드로 조합합니다.
- `serve`는 MC 서버를 엽니다. 표준 출력의 첫 줄에서 `ok`, `event == "ready"`, `protocol == 1`을 확인한 뒤 `result.bind`와 `result.port`를 클라이언트에 전달하세요. 로컬 시험은 `--port 0`으로 빈 포트를 자동 배정받을 수 있습니다.
- `stdio`는 소켓 없이 같은 프로세스의 값을 여러 번 설정하고 읽습니다. 이때 `running`은 서버가 없으므로 false입니다.

## 배포된 두 클라이언트 비교

시뮬레이터 ZIP의 루트에서 Python 3.10 이상, Java 17 이상, .NET 10 런타임을 사용합니다. [Kotlin CLI ZIP](https://github.com/plcmanjp/melsec-mc-kotlin/releases/tag/v0.3.0)과 [.NET CLI ZIP](https://github.com/plcmanjp/melsec-mc-dotnet/releases/tag/v0.2.0)을 각각 아래 경로에 풀어 둡니다. 첫 번째 경로에는 bin과 lib 폴더가 있어야 합니다.

```powershell
python -B examples/clients.py ./vplc.exe ./melsec-cli-0.3.0 ./dotnet/melsec-cli.dll --faults
```

루프백 임시 포트에서 두 클라이언트의 TCP와 UDP 응답을 대조합니다. 정상 비교 16건에 분할 응답, 지연, 오류 코드, 연결 종료, 응답 누락과 복귀를 더하면 28건입니다. 종료 코드 0, ok=true, checks=28, writeRequests=0을 확인하세요. ZR의 같은 주소 번호 16을 Kotlin에는 ZR10으로, .NET에는 ZR16으로 입력합니다.

## MC 프레임과 모듈 버퍼

MC 서버는 3E와 4E의 Binary 및 ASCII를 자동으로 구별합니다. 4E 응답은 요청 일련번호를 그대로 돌려줍니다. 직접 경로만 사용하며 실행 전 선택한 모델과 권한을 모든 형식에 동일하게 적용합니다. 일반 디바이스 ASCII는 Q 형식의 2자 코드와 6자리 주소를 받습니다. 한 글자 코드의 나머지 칸은 공백이나 별표입니다. ASCII 프레임의 ZR 필드는 Kotlin 규격에 맞춰 16진수로 해석합니다. 화면과 로컬 JSON에서는 10진수입니다.

일반 MC에서 모듈 번호 U는 0~FFF의 16진수, G는 10진수입니다. 로컬 set으로 메모리를 준비하고 클라이언트는 0401의 0080 또는 0082로 읽습니다. TCP는 최대 960워드, UDP는 최대 720워드입니다. 서보 프리셋은 기존 U1 범위를 유지하며 읽기 규칙 파일에서는 모듈 요청을 거부합니다.

```json
{"op":"set","values":{"U1\\G800":1234,"UA\\G800":7}}
{"op":"get","address":"U1\\G800","count":1}
```

`vplc.exe run --file examples/module.json`은 모듈별 메모리 분리를 확인합니다.

## 조건 코일

시험 시나리오에서 [logic.json](examples/logic.json)을 열거나 다음 명령으로 실행합니다.

```powershell
.\vplc.exe run --file examples/logic.json
```

`stdio` 또는 읽기 전용 루프백 MC 서버에서도 아래 JSON을 한 줄씩 입력할 수 있습니다.

```jsonl
{"op":"coil","address":"M10","when":"X0 & !X1 | X3","block":"X2","delayMs":500}
{"op":"set","values":{"X0":1}}
{"op":"scan","ms":499}
{"op":"get","address":"M10"}
{"op":"scan","ms":1}
{"op":"get","address":"M10"}
{"op":"set","values":{"X2":1}}
{"op":"get","address":"M10"}
```

위 세 번의 읽기 결과는 차례대로 0, 1, 0입니다. `when`에는 비트 주소와 반전 `!`, 논리곱 `&`, 논리합 `|`을 씁니다. 이 순서로 계산하며 괄호는 지원하지 않습니다. 식 하나는 최대 256자입니다. 예제에서는 X0이 켜지고 X1이 꺼지거나, X3이 켜지면 조건이 성립합니다. 선택 항목 `block`이 참이면 모든 분기를 차단합니다.

- 등록과 `set` 즉시 조건을 계산합니다. `delayMs`는 0~60000ms이며 생략하면 즉시 켜집니다. `scan`으로 1~60000ms씩 진행합니다. 조건이 끊기거나 차단되면 출력과 누적 시간이 즉시 0이 됩니다. 실제 대기나 통신 지연은 가상 시간에 포함되지 않습니다.
- 세션당 독립적인 M 또는 Y 출력 64개까지 등록합니다. 입력과 출력은 서로 다른 주소를 사용합니다. 같은 출력의 재등록과 직접 설정을 거부합니다. `clear`는 메모리, 코일과 타이머를 모두 초기화합니다.
- `q`, `iqr`, `iqr-compat` 일반 메모리에서 사용합니다. 데모, 읽기 규칙 파일, 가상 쓰기 허용, 사설 LAN과 함께 사용할 수 없습니다. 시나리오에서는 `get` 대신 `expect`로 확인합니다.

## JSON 시나리오

```powershell
.\vplc.exe run --file examples/monitor.json
.\vplc.exe run --file examples/servo.json
.\vplc.exe run --file examples/diagnostics.json
```

`run`은 UTF-8 JSON 파일의 모든 단계를 먼저 검사합니다. 루프백 TCP 서버를 열고 각 expect에서 선택한 통신 방식의 읽기 요청을 보내 응답을 비교한 뒤 서버를 닫습니다. 기본 포트는 자동 배정됩니다. 고정 포트가 필요한 경우 파일 경로 뒤에 `--port 5007`을 추가하세요. 시나리오 파일에는 외부 접속 주소나 실행 명령을 넣을 수 없습니다.

```json
{
  "preset": "q",
  "steps": [
    {"op":"set","values":{"D100":42}},
    {"op":"expect","address":"D100","values":[42]},
    {"op":"fault","value":"Drop"},
    {"op":"expect","address":"D100","error":"timeout","timeoutMs":300},
    {"op":"fault","value":"None"},
    {"op":"expect","address":"D100","values":[42]}
  ]
}
```

- preset은 아래 표의 MC 프리셋 다섯 가지 또는 `modbus-tcp`입니다. steps에는 set, clear, demo, mode, fault와 함께 wait, expect를 사용합니다. `{"op":"wait","ms":500}`처럼 1~60000ms 기다릴 수 있습니다.
- expect는 주소와 함께 values 또는 error 중 하나를 지정합니다. values는 연속된 워드나 비트의 배열입니다. error는 timeout, disconnect, bad_length, end_code_0051을 지원합니다. 오류 검사는 1점을 읽습니다. 응답 제한 timeoutMs는 50~30000이며 기본 1500입니다.
- 파일은 최대 256KiB, 1~256단계, expect 최소 1개입니다. 대기 시간과 응답 제한의 합은 300초 이내입니다. 지연 시험은 짧은 제한과 긴 지연을 함께 지정하면 timeout으로 확인할 수 있습니다.
- 표준 출력에 JSON 한 줄을 반환합니다. checks, passed, failed와 results의 step(1부터 시작), expected, actual, elapsedMs를 확인하세요. 불일치 후에도 다음 검사를 실행합니다. status.errors에는 의도한 통신 오류도 포함됩니다. 시나리오 성공 여부는 ok로 판단하세요.
- 종료 코드는 전체 일치 0, 불일치 1, 파일 또는 옵션 오류 2, 바인딩 오류 3입니다. 결과는 내장 클라이언트가 관측한 통신 동작을 나타냅니다. 다른 앱의 표시나 복구는 해당 앱에서 따로 확인하세요.

## 자동화

[Python 예제](examples/agent.py)는 표준 라이브러리만 사용합니다. `python examples/agent.py`를 실행하면 임시 포트로 열고 위치와 BUSY의 변화를 확인한 뒤 종료합니다. 실행 파일 경로를 첫 인수로 지정해도 됩니다.

입출력은 UTF-8 JSON Lines입니다. 명령별로 한 줄을 쓰고 개행 후 flush하세요. 응답의 `id`는 요청의 선택적 `id`와 같습니다. 성공 시 `ok`와 `result`, 실패 시 `ok=false`, `error`, `message`를 확인합니다. 한 줄은 최대 65,536자입니다. 아래 명령은 위의 QD77MS4 서버에 순서대로 보낼 수 있습니다.

```jsonl
{"id":1,"op":"mode","value":"on"}
{"id":2,"op":"get","address":"G800","count":2}
{"id":3,"op":"get","address":"X1C"}
{"id":4,"op":"status"}
{"id":5,"op":"logs","limit":5}
{"id":6,"op":"stop"}
```

| 명령 | 용도 |
|---|---|
| status | 서버, 포트, 연결 수, 요청 수, 쓰기 시도 수, 오류 수, 램프 상태 확인 |
| get | address부터 count개 읽기. 기본 1개. G 주소는 `G800` 또는 JSON 문자열 `"U1\\G800"`으로 표기 |
| mode | 서보 전용. value에 on, off, toggle 지정 |
| set | 일반 전용. `{"op":"set","values":{"D100":42,"M1":1}}`처럼 로컬 가상 메모리에 일괄 기록. 워드는 0~65535, 비트는 0 또는 1 |
| clear | 일반 전용. 직접 기록한 값 삭제 |
| demo | 일반 전용. enabled에 true 또는 false 지정 |
| fault | serve 전용. value에 None, Delay, Drop, Disconnect, Split, BadLength, EndCode 중 하나를 지정. Delay에서 delayMs는 1~30000 |
| logs | 최근 로그를 result.lines로 조회. limit은 1~100, 기본 10 |
| stop | 서버 종료를 기다려 마지막 상태를 반환하고 프로세스 종료 |

정상 종료 코드는 0입니다. 잘못된 JSON 명령과 길이 초과는 오류를 반환하고 다음 줄을 처리하며 종료 코드는 1입니다. 잘못된 UTF-8은 1로 종료합니다. 시작 옵션 오류는 2, 소켓 바인딩 실패는 3입니다. 기본적으로 표준 입력이 닫히면 종료됩니다. `serve --duration-ms`를 1~86400000으로 지정하면 입력이 닫혀도 시한까지 유지되며 그 전에 stop으로 종료할 수 있습니다. 시한이 끝나면 `event=stopped`를 출력합니다.

## 통신 범위

| --preset | 시험 범위 | 램프 켜짐 조건에서 1인 입력 |
|---|---|---|
| q (기본) | Q 일반 메모리 | 데모 또는 사용자 설정 |
| iqr-compat | R04CPU, Q 호환 24비트 주소, 읽기 0401/0000 및 0001 | 데모 또는 사용자 설정 |
| iqr | iQ-R 확장 32비트 주소, 읽기 0401/0002 및 0003 | 데모 또는 사용자 설정 |
| qd77ms4 | U1 1축 G800~G899, 0401/0080 | X18, X1C |
| rd77ms2 | U1 1축 G2400~G2499, 0401/0082 | X20, 버퍼 G2417의 13번 비트 |

일반 모드에서 SD(워드)와 SM(비트)은 십진수 주소를 씁니다. 두 종류 모두 데모 중에도 0으로 시작하고 CPU 상태에 따라 자동으로 바뀌지 않습니다. [통신 진단 예제](examples/diagnostics.json)는 `iqr-compat`에서 SD0 기본값을 읽고 SM400을 켰다가 끄는 과정 등을 6회 비교합니다.

서보는 `--servo-preset`으로도 선택할 수 있습니다. X는 16진수이며 두 모델 모두 일반 X 읽기는 0401/0001입니다. 서보 모드는 TCP 읽기 전용이며 `--mode toggle`은 2초마다 전환합니다. 고정 시험에는 `--mode on` 또는 `--mode off`를 사용하세요.

기본 통신은 127.0.0.1의 TCP 5007입니다. 일반 모드에서는 `--demo`, `--transport tcp|udp|both`를 지원합니다. `--allow-writes`는 일반 MC 모드와 Modbus TCP에서 클라이언트의 가상 쓰기를 허용합니다. 로컬 set은 이 옵션과 독립적입니다. UDP는 루프백 읽기 전용입니다.

사설 LAN은 격리된 시험망에서만 사용하세요. `--bind`에 PC의 사설 IPv4, `--peer`에 허용할 다른 한 대의 사설 IPv4, `--port`에 1~65535를 지정합니다. LAN은 TCP만 지원합니다. 상대 IP 제한 외에 인증이나 암호화는 제공하지 않습니다.

## Modbus TCP

```powershell
.\vplc.exe run --file examples/modbus.json
.\vplc.exe serve --protocol modbus-tcp --unit 1 --port 0
```

옵션을 생략하면 기존 MC 동작을 유지합니다. Modbus의 기본값은 루프백 TCP 읽기 전용이며 Unit ID는 1~247, 기본 1입니다. 잘못된 Unit ID, Protocol ID 또는 헤더 길이는 연결 종료로 처리합니다. MC 프리셋과 규칙 파일, UDP, 자동 데모를 함께 지정할 수 없습니다. ready의 protocol 1은 제어 형식 버전입니다. result의 wireProtocol, unit, bind, allowedPeer, port, writeEnabled에서 서버 설정을 확인합니다.

```powershell
vplc.exe serve --protocol modbus-tcp --allow-writes --port 0
```

`--allow-writes`를 추가하면 가상 코일에 FC05(FF00 또는 0000)와 FC15(1~1968점), 가상 홀딩 레지스터에 FC06과 FC16(1~123워드)을 허용합니다. FC15는 하위 비트부터 채우고 남는 비트는 0으로 설정합니다. FC16은 상위 바이트부터 전송합니다. 요청 전체가 유효할 때만 반영하고 phase를 한 번 올립니다. 미지원 기능과 비허용 쓰기는 예외 01, 주소 초과는 02, 잘못된 값과 길이는 03입니다. writeRequests는 거부된 쓰기 시도도 집계합니다.

사설 LAN 시험은 위의 `--bind`, `--peer`, `--port` 조건을 따릅니다. LAN 접속과 쓰기 허용은 각각 선택합니다. `run` 시나리오는 루프백 읽기 전용으로 유지합니다.

| 기능 | 주소 예 | 한 번에 읽을 수 있는 점수 |
|---|---|---|
| FC01 코일 | coil:10 | 1~2000 |
| FC02 이산 입력 | discrete:0 | 1~2000 |
| FC03 홀딩 레지스터 | holding:0 | 1~125 |
| FC04 입력 레지스터 | input:0 | 1~125 |

주소는 0~65535 사이의 십진수입니다. 아래 명령은 한 줄씩 전송합니다.

```json
{"op":"set","values":{"coil:10":1,"holding:0":4660}}
{"op":"get","address":"holding:0","count":1}
{"op":"failCoil","address":"coil:10"}
{"op":"failCoil","address":""}
{"op":"trace","after":0}
{"op":"stop"}
```

`failCoil`은 지정한 코일이 요청 범위에 포함된 FC01에만 예외 04를 반환합니다. 빈 주소로 해제합니다. `get`은 로컬 메모리를 읽으므로 통신 장애가 적용되지 않습니다. set, clear 및 failCoil 성공 시 phase가 증가합니다. clear는 메모리 값만 지웁니다. trace는 아래와 같은 페이지 규칙을 따릅니다. 잘못된 헤더를 거부한 경우에는 헤더만 기록합니다.

[시나리오](examples/modbus.json)에서는 `preset`을 `modbus-tcp`로 지정하며 Unit 1로 시험합니다. set, clear, wait, failCoil, expect를 사용할 수 있습니다. 예외 04를 기대할 때 `"error":"modbus_04"`를 지정합니다.

## MC 읽기 규칙과 통신 기록

```powershell
.\vplc.exe serve --preset iqr-compat --port 0 --rules examples/reads.json
```

[규칙 파일](examples/reads.json)은 UTF-8 JSON이며 최대 262144바이트입니다. `serve`의 일반 메모리 프리셋에서 루프백 TCP 읽기 전용으로 사용합니다. 시작 전에 검증하며 변경하려면 새 세션을 엽니다. CPU 모델 조회와 MC 쓰기는 거부합니다. 실행 중 `clear`, `demo`, 전체 `fault` 명령은 사용할 수 없습니다.

- `allow`는 주소와 점수가 정확히 일치하는 읽기만 허용합니다. 생략하면 지원하는 디바이스 읽기를 모두 허용합니다. 허용 목록 밖의 유효한 읽기는 C059를 반환합니다.
- `zrWords`는 0부터 시작하는 가상 ZR 워드 수입니다. 64이면 ZR63까지 읽을 수 있습니다. 한 점이라도 경계를 넘으면 C056을 반환합니다. 0이면 ZR 읽기가 모두 경계를 벗어납니다. 생략하면 별도 경계를 적용하지 않습니다.
- `faults`는 주소와 점수가 일치하는 읽기에만 적용합니다. `value`는 Delay, Drop, Disconnect, Split, BadLength 또는 EndCode입니다. Delay에는 `delayMs` 1~30000, EndCode에는 `code`로 0000 이외의 네 자리 16진수 문자열을 지정합니다. Drop은 응답 생략, Disconnect는 연결 종료입니다. 규칙에 의한 오류 코드 뒤에는 경로 5바이트와 명령 및 서브명령 4바이트가 붙습니다.
- 세 필드 중 하나 이상이 필요합니다. 목록은 각각 1~256개이며 중복과 도달할 수 없는 장애를 거부합니다. 허용 목록, ZR 경계, 장애 순으로 적용합니다.
- 로컬 `set` 한 번으로 여러 주소를 설정하면 `phase`가 1 증가합니다. 읽을 때의 단계가 기록됩니다. 별도 요청 간에는 단계가 바뀔 수 있습니다.

```json
{"op":"trace","after":0,"limit":32}
```

일반 MC, 서보, MC 규칙 세션과 Modbus TCP에서 지원합니다. 완료 순서로 최근 1024건을 보관합니다. `entries`의 마지막 `sequence`를 다음 `after`로 사용합니다. `limit`은 1~100입니다. `last`는 서버의 최신 번호이고 `lost`는 요청한 위치 이후 이미 사라진 건수입니다. 누락 없이 확인하려면 정지 전에 클라이언트를 닫고 마지막 페이지까지 읽으세요. `ticks`는 단조 시계이며 `frequency`는 초당 틱 수입니다. `connection`은 연결 번호입니다. `request`와 `response`는 16진수입니다. 응답을 생략하거나 전송을 끝내지 못하면 `response`는 null입니다. 이 기록은 완성된 요청에 대한 서버 처리 결과이며 상대의 수신 여부를 보장하지 않습니다.
