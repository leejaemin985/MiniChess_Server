# MiniChess Server

미니체스 온라인 대전 서버다. ASP.NET Core(net8.0) WebSocket 하나로 클라이언트를 받아 둘씩 짝지어 경기를 연다.
경기 규칙과 메시지 형식은 직접 갖지 않고 `Core/` 서브모듈(`MiniChess_Core`)의 `MiniChess.Core` 와 `MiniChess.Protocol` 을 쓴다.

이 문서는 코드를 처음 읽는 사람(AI 포함)이 어디를 보면 되는지 빠르게 찾게 하는 지도다.
세부 동작은 각 타입의 요약 주석과 테스트가 기준이다. 문서와 코드가 다르면 코드가 맞고, 이 문서를 고친다.
규칙 엔진과 프로토콜은 `Core/README.md`, 게임 규칙은 `Core/GAME_DESIGN.md` 를 본다.

## 1. 저장소 구성

| 경로 | 내용 |
|---|---|
| `src/MiniChess.Server/Program.cs` | 진입점. `/ws` 에서 WebSocket 을 받아 `Lobby` 에 넘긴다 |
| `src/MiniChess.Server/Connections/PlayerConnection.cs` | 연결 하나. 텍스트 메시지 받기(무응답 시간 초과), 보내기 큐(잠금을 쥔 채 네트워크를 기다리지 않게) |
| `src/MiniChess.Server/Matches/Lobby.cs` | 참가 검사(버전, 설정 지문)와 짝짓기(빠른 대전, 친구 대련 방 코드). 연결 하나의 수명을 돈다 |
| `src/MiniChess.Server/Matches/MatchRoom.cs` | 경기 하나. 명령, 시간 초과, 끊김을 잠금으로 하나씩 처리하고 팀마다 시점을 걸러 보낸다 |
| `src/MiniChess.Server/Matches/MatchRecord.cs` | 재현 기록(시드 + 상태를 바꾼 일의 순서)과 다시 진행(`Replay`) |
| `src/MiniChess.Server/Matches/MatchOptions.cs` | 시간 제한과 경기 생성. 기본값은 Protocol 의 확정 값이고 테스트에서만 바꾼다 |
| `tests/MiniChess.Server.Tests/` | xUnit. `MatchFlowTests` 는 실제 WebSocket 으로 두 클라이언트를 붙여 경기 흐름과 방어를 본다 |
| `Core/` | 서브모듈(`MiniChess_Core`). 이 저장소에서 고치지 않는다 |
| `StartServer.bat` | 같은 네트워크(LAN)에서 열기. 포트 5055, 주소 `ws://<이 PC IP>:5055/ws` |

- 테스트: `dotnet test MiniChess.Server.sln`. main 에 push 하거나 PR 을 올리면 GitHub Actions(`.github/workflows/ci.yml`)가 서브모듈까지 받아 빌드와 테스트를 돌리며, 빌드 경고도 실패로 본다.
- 클라이언트 쪽 짝은 Unity 저장소(`MiniChess_unity`)의 `Assets/Scripts/Client/Network/`(`OnlineMatchClient`, `ServerConnection`)다.

## 2. 깨면 안 되는 규칙

1. **경기 상태는 `MatchRoom` 만 바꾸고, 잠금(`_lock`) 안에서 한 번에 하나씩 바꾼다.** 명령, 턴 시간 초과, 끊김이 동시에 와도 차례로 처리된다. 잠금 안에서는 네트워크를 기다리지 않는다(`PlayerConnection.Send` 는 큐에 넣기만 한다).
2. **코어 예외는 경기 무효로 바꾼다.** 경기를 바꾸는 코어 호출은 `Guard` 안에서, 시점(스냅샷, 이벤트) 만들기는 `SendViews` 안에서 한다. 새 진입점을 만들어도 이 둘을 거치게 한다. 무효 처리하면 로그에 재현 기록이 남는다(4장).
3. **경기를 바꾸는 일은 모두 `MatchRecord.Run` 경로로 실행하고 재현 기록에 넣는다.** 서버가 시간 초과로 대신 하는 일(턴 종료, 무작위 배치)도 그 팀의 명령으로 낸다. 그래서 `Replay` 가 서버와 같은 경기를 만든다.
4. **각 연결에는 자기 팀 시점만 보낸다.** 스냅샷은 `GetSnapshot(team)`, 이벤트는 `GetVisibleEvents(team, events)`. 상대 덫, 포격 조준 칸, 배치 단계의 상대 배치는 빠진다(숨김 규칙은 Core 의 `GameVisibility`, `GameProjection`).
5. **경기 시드는 클라이언트에 보내지 않는다.** 무작위 배치 난수도 경기 시드와 따로 만든다(배치 결과로 시드를 좁히지 못하게).
6. **참가는 버전과 설정이 같을 때만 받는다.** `JoinMatchMessage` 의 `ProtocolVersion` 과 `ConfigHash` 가 서버와 다르거나 없는 방 코드면 이유를 `ErrorMessage` 로 보내고 닫는다.

## 3. 처리 흐름

### 연결 하나 (`Lobby.RunAsync`)
접속 → 첫 메시지가 `JoinMatch` 인지와 버전/설정 지문 확인 → 참가 방식대로 짝짓기(`Enter`) → 메시지 루프(`Ping` 은 `Pong`, 명령은 방으로) → 끊기면 `LeaveAsync`(대기 칸과 방 코드 정리, 방에 끊김 알림).
- **빠른 대전**(`MatchMode.Quick`): 빠른 대전 대기자가 있으면 짝지어 `MatchRoom` 을 만들고 `Start`, 없으면 대기자가 된다(대기 칸 하나).
- **친구 대련**: 방 만들기(`CreateRoom`)는 방 코드를 발급해 `RoomCreatedMessage` 로 알려 주고 기다린다. 방 참가(`JoinRoom`)는 그 코드의 방을 만든 사람과 짝짓고 코드를 지운다. 없는 코드면 거절한다. 코드는 암호학적 난수로 만들고 형식은 Protocol 의 `RoomCodes` 다.
- 두 방식은 서로 섞이지 않는다. 방 목록은 없다. 경기방은 서로 독립이라 여러 경기가 동시에 돈다.
- 방을 연결에 알려 주기 전에 `Start` 로 경기 시작을 보낸다(`StartMatch`). 짝지은 직후 상대가 끊겨도 경기 시작이 종료 알림보다 먼저 나간다.

### 경기 하나 (`MatchRoom`)
- **명령**(`HandleAsync`): 요청 번호 확인 → `Guard(Apply)` → 바뀐 상태를 양쪽에 보냄(`BroadcastUpdate`) → 보낸 쪽에 결과(`CommandResult`). 상태가 결과보다 먼저 가야 보낸 쪽이 결과를 받을 때 이미 새 상태로 그려져 있다.
- **요청 번호**: 같은 번호가 다시 오면 실행하지 않고 저장해 둔 결과를 다시 보내고, 더 작은 번호는 무시한다. 지금 클라이언트는 다시 보내지 않으며 재접속을 넣을 때를 위한 것이다.
- **턴 시간 초과**(`TurnTime`, 기본 `OnlineMatch.TurnTimeSeconds`): 그 팀 대신 턴 종료 명령을 낸다.
- **배치 시간 초과**(`SetupTime`, 기본 `OnlineMatch.SetupTimeSeconds`): 아직 배치하지 않은 팀 대신 무작위 배치 명령을 낸다(`OnlineMatch.RandomPlacement`).
- **끊김**(`DisconnectAsync`): 전투 중이면 남은 쪽 승리, 배치 단계면 승자 없이 끝낸다. 재접속은 없다.
- **경기 종료**: 마지막 상태를 보낸 뒤 두 연결을 닫는다(`CloseIfOver`). 클라이언트는 받은 상태로 종료를 알고 있으므로 끊김 안내를 띄우지 않는다.
- **무효 처리**: 명령 처리 중 예외면 종료 이벤트(`GameEndReason.Aborted`)를 보내고 결과는 `ServerError`. 시점을 만들지 못한 경우는 종료 이벤트도 보낼 수 없어 `ErrorMessage` 를 보내고 닫는다.

### 연결 확인과 시간 값
| 값 | 정의 | 뜻 |
|---|---|---|
| `ProtocolInfo.PingIntervalSeconds` | Protocol | 클라이언트가 Ping 을 보내는 간격 |
| `ProtocolInfo.ConnectionTimeoutSeconds` | Protocol | 이 시간 동안 아무것도 받지 못하면 끊긴 것으로 본다(양쪽 모두) |
| `ProtocolInfo.MaxMessageBytes` | Protocol | 메시지 하나의 최대 크기. 넘으면 끊는다 |
| `OnlineMatch.TurnTimeSeconds`, `SetupTimeSeconds` | Protocol | 턴, 배치 제한 시간 |
| `MatchOptions.SendTimeout` | 서버 | 보내기 하나의 제한 시간. 넘거나 보내기 큐가 넘치면 끊는다 |

## 4. 로그와 재현

- 한 줄 로그에 접속/끊김, 경기 생성(시드), 명령 결과, 시간 초과가 남는다. 메시지 본문까지 보려면 `appsettings` 의 `Logging:LogLevel` 에 `"MiniChess.Server.Connections": "Debug"` 를 넣는다.
- 무효 처리하면 오류 로그에 `seed=... replay={...}` 가 남는다. `replay` 값을 `MatchRecord.Replay(json, MatchOptions.CreateGame)`(기본 `OnlineMatch.Create`)에 넣으면 같은 경기를 같은 순서로 다시 진행해 같은 예외를 낸다. 테스트로 옮겨 원인을 찾는다(`MatchFlowTests.CoreException_AbortsTheMatch_AndLogsAReplayThatReproducesIt` 참고).

## 5. 작업별 체크리스트

### Core 갱신
1. Core 저장소에서 고치고 push 한다(이 저장소의 `Core/` 에서 고치지 않는다).
2. 이 저장소와 Unity 저장소의 서브모듈 포인터를 같은 Core 커밋으로 올린다. 버전이나 설정 지문이 다르면 클라이언트가 참가하지 못한다.
3. `dotnet test MiniChess.Server.sln` 으로 확인한다. 포인터 커밋 메시지는 `chore(Core): 클라이언트와 코어 <sha> 동기화 (요약)`.

### 방의 처리 추가와 변경
- 경기를 바꾸는 새 처리는 잠금 안에서 `Guard` 로 감싸고, 코어 호출은 `Apply`(재현 기록)로 한다. 시점 메시지는 `SendViews` 로 보낸다.
- 클라이언트가 받는 메시지나 그 순서를 바꾸면 Unity 저장소의 `OnlineMatchClient` 도 같이 본다(특히 연결이 닫히는 순간: 클라이언트는 닫히기 전에 받은 상태와 오류로 안내를 정한다).
- `MatchFlowTests` 에 실제 WebSocket 흐름으로 테스트를 넣는다. 시간 값은 `WithOptions` 로 줄인다.

## 6. 이 문서를 고쳐야 할 때

- 파일을 추가, 삭제, 이름 변경했을 때(1장)
- 2장의 규칙이 바뀌었을 때(잠금, 예외 처리, 재현 기록, 시점, 참가 검사)
- 연결이나 경기의 처리 순서, 시간 값의 위치가 바뀌었을 때(3장)
- 로그 형식이나 재현 방법이 바뀌었을 때(4장)
