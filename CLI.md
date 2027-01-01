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
| status | 서버, 포트, 연결 수, MC 요청 수, 쓰기 시도 수, 오류 수, 램프 상태 확인 |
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
| iqr | iQ-R 확장 일반 메모리 | 데모 또는 사용자 설정 |
| qd77ms4 | U1 1축 G800~G899, 0401/0080 | X18, X1C |
| rd77ms2 | U1 1축 G2400~G2499, 0401/0082 | X20, 버퍼 G2417의 13번 비트 |

서보는 `--servo-preset`으로도 선택할 수 있습니다. X는 16진수이며 두 모델 모두 일반 X 읽기는 0401/0001입니다. 서보 모드는 TCP 읽기 전용이며 `--mode toggle`은 2초마다 전환합니다. 고정 시험에는 `--mode on` 또는 `--mode off`를 사용하세요.

기본 통신은 127.0.0.1의 TCP 5007입니다. 일반 모드에서는 `--demo`, `--transport tcp|udp|both`를 지원합니다. `--allow-writes`는 일반 모드에서만 TCP 클라이언트의 가상 쓰기를 허용합니다. 로컬 set은 이 옵션과 독립적입니다. UDP는 루프백 읽기 전용입니다.

사설 LAN은 격리된 시험망에서만 사용하세요. `--bind`에 PC의 사설 IPv4, `--peer`에 허용할 다른 한 대의 사설 IPv4, `--port`에 1~65535를 지정합니다. LAN은 TCP만 지원합니다. 상대 IP 제한 외에 인증이나 암호화는 제공하지 않습니다.
