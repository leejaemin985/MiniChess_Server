# MiniChess Server

미니체스 온라인 대전 서버다. ASP.NET Core(net8.0) WebSocket 으로 클라이언트를 받아 로비의 두 자리 대기방에 넣고, 방의 두 사람이 모두 준비하면 인게임 세션을 배정한다. 클라이언트는 배정받은 세션에 인게임 연결로 따로 들어가 경기를 하고, 끝나면 같은 대기방으로 돌아온다.
경기 규칙과 메시지 형식은 직접 갖지 않고 `Core/` 서브모듈(`MiniChess_Core`)의 `MiniChess.Core` 와 `MiniChess.Protocol` 을 쓴다.

이 문서는 코드를 처음 읽는 사람(AI 포함)이 어디를 보면 되는지 빠르게 찾게 하는 지도다.
세부 동작은 각 타입의 요약 주석과 테스트가 기준이다. 문서와 코드가 다르면 코드가 맞고, 이 문서를 고친다.
규칙 엔진과 프로토콜은 `Core/README.md`, 게임 규칙은 `Core/GAME_DESIGN.md` 를 본다.

## 1. 저장소 구성

서버는 세 계층이다. 의존은 위에서 아래 한 방향이다.

| 계층 | 하는 일 | 위치 |
|---|---|---|
| 진입 | 접속을 받아 첫 메시지를 검사(버전, 설정 지문)하고 로비나 인게임으로 넘긴다 | `src/MiniChess.Server/Entry/`, `Program.cs` |
| 로비 | 대기방(빠른 입장, 방 만들기, 방 Id 로 입장, 경기 뒤 복귀)과 준비. 두 사람이 준비하면 인게임 세션을 만들어 배정한다 | `src/MiniChess.Server/Lobby/` |
| 인게임 | 경기 세션. 좌석 토큰으로 들어온 연결만 받아 경기를 진행한다. 로비와 ASP.NET 을 모른다 | `src/MiniChess.Server.Game/`(별도 라이브러리) |

| 경로 | 내용 |
|---|---|
| `src/MiniChess.Server/Program.cs` | 진입점. 운영 설정을 읽고, `/ws`(로비 연결)와 `/game`(인게임 연결, Protocol 의 `ProtocolInfo.GamePath`)의 WebSocket 요청을 `ClientEntry` 로 넘긴다. 방 목록 `/rooms`(HTTP, `ProtocolInfo.RoomsPath`, 이 경로만 CORS), 서버를 끌 때의 처리와 운영 확인 주소 `/status`(3장)를 건다. 프록시가 보낸 클라이언트 주소 읽기(`X-Forwarded-For`)와 콘솔, 파일 로그를 설정한다 |
| `src/MiniChess.Server/appsettings.json` | 서버 운영 설정(`MiniChess` 절). 항목은 3장 "운영 설정" |
| `src/MiniChess.Server/ServerOptions.cs` | 연결 설정(무응답 제한, 보내기 제한, 첫 메시지 제한, 연결 수 상한, 믿을 프록시)과 설정 지문 |
| `src/MiniChess.Server/LogOptions.cs` | 파일 로그 설정(폴더, 남길 파일 수) |
| `src/MiniChess.Server/Connections/PlayerConnection.cs` | 연결 하나. 텍스트 메시지 받기(무응답 시간 초과), 보내기 큐(잠금을 쥔 채 네트워크를 기다리지 않게). 대기방과 세션에는 `IGameClient` 로 넘어간다 |
| `src/MiniChess.Server/Entry/ClientEntry.cs` | 연결 하나의 입구: 연결로 감싸 연결 목록에 넣고(연결 수 제한) → 첫 메시지 검사 → 로비나 인게임으로 넘김 → 남은 메시지를 보내고 닫음 |
| `src/MiniChess.Server/Entry/ConnectionRegistry.cs` | 지금 열린 연결 목록. 전체와 주소(IP)별 연결 수 제한, 서버를 끌 때 남은 연결 정리 |
| `src/MiniChess.Server/Entry/EntryCheck.cs` | 첫 메시지 받기와 검사(종류, 프로토콜 버전, 설정 지문). 맞지 않으면 이유를 보내고 닫는다 |
| `src/MiniChess.Server/Entry/GameEntry.cs` | 인게임 연결 하나의 수명(첫 메시지 검사 뒤): 토큰으로 입장 → 메시지 루프 → 퇴장 |
| `src/MiniChess.Server/Entry/SeatMessages.cs` | 좌석에 들어간 인게임 연결의 메시지 처리(Ping, 명령과 재동기화 요청을 좌석으로) |
| `src/MiniChess.Server/Entry/LobbyEntry.cs` | 로비 연결 하나의 수명(첫 메시지 검사 뒤): 방에 들어감(복귀 포함) → 준비와 Ping → 퇴장 |
| `src/MiniChess.Server/Lobby/Matchmaker.cs` | 대기방 규칙. 방을 찾거나 만들고, 방 상태를 알리고, 두 사람이 준비하면 세션을 만들어 `GameAssigned` 를 보내고 로비 연결을 닫는다. 경기가 끝나면(`GameHost.SessionEnded`) 복귀를 기다리고 시간이 지나면 자리를 비운다. 방 목록(`ListRooms`)을 만든다. 서버를 끌 때 방에 있던 연결을 닫는다 |
| `src/MiniChess.Server/Lobby/RoomRegistry.cs` | 서버의 대기방 목록. 방 Id, 방에 있는 연결, 배정한 세션으로 찾고, 들어갈 수 있는 방을 오래된 것부터 찾는다. 서버 자리 대기열. 방 Id 발급 |
| `src/MiniChess.Server/Lobby/PlayerIds.cs` | PlayerId 계산: 클라이언트의 플레이어 키를 서버 비밀값(켤 때마다 새로 만듦)으로 HMAC. 저장하는 것은 없다 |
| `src/MiniChess.Server/Lobby/Room.cs` | 대기방 하나(방 Id, 자리, 배정한 세션)와 자리(`RoomSeat`: 플레이어, 방 토큰, 준비, 지금 연결) |
| `src/MiniChess.Server/Lobby/LobbyOptions.cs` | 대기방 운영 설정(경기 뒤 복귀 시간, 방 목록 상한) |
| `src/MiniChess.Server.Game/GameHost.cs` | 도는 세션 목록. 세션을 만들어 좌석 토큰을 내주고(`TryCreate`, 세션 수 제한), 토큰으로 들어오는 연결을 좌석에 앉힌다(`Enter`). 세션이 끝나면 알린다(`SessionEnded`). 서버를 끌 때 남은 세션을 끝낸다(`Shutdown`) |
| `src/MiniChess.Server.Game/GameHostOptions.cs` | 세션 목록 운영 설정(동시 세션 수) |
| `src/MiniChess.Server.Game/GameSession.cs` | 경기 하나. 입장, 명령, 시간 초과, 끊김과 재접속, 서버 종료를 잠금으로 하나씩 처리하고 팀마다 시점을 걸러 보낸다 |
| `src/MiniChess.Server.Game/GameSeat.cs` | 좌석 손잡이(`GameSeat`), 입장 결과, 세션 표(`GameSessionTicket`: 세션 Id 와 좌석별 토큰) |
| `src/MiniChess.Server.Game/Refusal.cs` | 거절(클라이언트에 보낼 연결 오류 코드와 로그용 설명) |
| `src/MiniChess.Server.Game/PlayerProfile.cs` | 좌석에 앉을 플레이어(닉네임, PlayerId). 세션이 경기 시작 메시지로 양쪽에 알린다 |
| `src/MiniChess.Server.Game/SessionToken.cs` | 좌석 토큰(256비트 난수, 일정 시간 비교) |
| `src/MiniChess.Server.Game/GameSessionOptions.cs` | 시간 제한(턴, 배치, 입장, 재접속 유예)과 경기 생성. 입장과 재접속 유예는 운영 설정, 턴과 배치는 Protocol 의 확정 값(테스트에서만 바꾼다) |
| `src/MiniChess.Server.Game/MatchRecord.cs` | 재현 기록(시드 + 상태를 바꾼 일의 순서)과 다시 진행(`Replay`) |
| `src/MiniChess.Server.Game/IGameClient.cs` | 세션이 아는 연결의 모양(보내기, 닫기) |
| `tests/MiniChess.Server.Game.Tests/` | 인게임 단위 테스트. 가짜 연결(`FakeClient`)과 가짜 시계(`FakeTimeProvider`)로 소켓과 실제 대기 없이 돈다. `GameSessionTests`(세션 하나. 가짜 연결은 받은 상태 갱신의 차이를 클라이언트처럼 적용해 해시로 확인한다), `GameHostTests`(세션 수 제한, 서버 종료, 여러 세션 동시 진행) |
| `tests/MiniChess.Server.Tests/` | 실제 WebSocket 통합 테스트: `ClientEntryTests`(연결 수 제한, 첫 메시지 제한 시간, 프록시가 보낸 클라이언트 주소, `/status`, `/rooms` 와 CORS), `LobbyTests`(참가 검사, 닉네임, 대기방 입장과 준비, 경기 배정, 가득 찬 서버), `GameEntryTests`(토큰 입장), `MatchFlowTests`(대기방 → 인게임 연결로 경기 흐름, 상태 갱신의 차이와 재동기화, 재접속, 경기 뒤 방 복귀와 다음 경기, 서버 종료. `TestClient` 는 차이로 온 상태 갱신에 맞춘 스냅샷을 채워 둔다). 소켓 없는 단위 테스트: `ConnectionRegistryTests`(연결 수 제한 규칙), `MatchmakerTests`(대기방 규칙, 준비 풀림, 복귀와 복귀 시간(가짜 시계), 서버 자리 대기열, 방 목록 순서와 상한, 닉네임 검사, PlayerId), `PlayerConnectionTests`(보내기 큐, 로그의 토큰과 키 가림). 통합 테스트에서 두 사람을 한 방에 넣을 때는 한쪽이 방을 만들고 다른 쪽이 그 Id 로 들어온다(`MatchSteps.EnterOneRoomAsync`. 앞 테스트가 남긴 방과 섞이지 않게). 테스트 서버는 보낸 쪽 주소가 없으므로, 주소가 필요한 테스트는 `ServerFactory.With(remoteAddress:)` 로 정한다 |
| `Core/` | 서브모듈(`MiniChess_Core`). 이 저장소에서 고치지 않는다 |
| `StartServer.bat` | 같은 네트워크(LAN)에서 열기. 포트 5055, 주소 `ws://<이 PC IP>:5055/ws` |

- 테스트: `dotnet test MiniChess.Server.sln`(두 테스트 프로젝트). main 에 push 하거나 PR 을 올리면 GitHub Actions(`.github/workflows/ci.yml`)가 서브모듈까지 받아 빌드와 테스트를 돌리며, 빌드 경고도 실패로 본다.
- 클라이언트 쪽 짝은 Unity 저장소(`MiniChess_unity`)의 `Assets/Scripts/Client/Network/`(`OnlineMatchClient`, `ServerConnection`)다.

## 2. 깨면 안 되는 규칙

1. **경기 상태는 `GameSession` 만 바꾸고, 잠금(`_lock`) 안에서 한 번에 하나씩 바꾼다.** 입장, 명령, 시간 초과, 끊김이 동시에 와도 차례로 처리된다. 잠금 안에서는 네트워크를 기다리지 않는다(`IGameClient.Send` 는 큐에 넣기만 한다).
2. **인게임(`MiniChess.Server.Game`)은 로비와 호스트를 모른다.** 이 라이브러리는 Core 만 참조한다. 연결은 `IGameClient`, 시간은 `TimeProvider` 로만 다룬다. 밖에서는 `GameHost` 와 `GameSeat` 으로만 세션을 다룬다.
3. **좌석에는 토큰으로만 들어간다.** 토큰을 가진 연결이 그 좌석(팀)의 주인이다. 토큰은 배정받은 사람에게만 보낸다(`GameAssigned`). 토큰 값은 로그에 남기지 않는다(`SessionToken`, `GameSessionTicket` 의 `ToString` 은 값을 숨기고, 연결의 메시지 본문 Debug 로그도 토큰 값을 가린다). 대기방 자리로 돌아오는 방 토큰(`RoomToken`, 같은 `SessionToken` 형식)과 참가 메시지의 플레이어 키(`PlayerKey`)도 같은 비밀이라 그 사람에게만 보내고 Debug 로그에서 가린다.
4. **코어 예외는 경기 무효로 바꾼다.** 경기를 바꾸는 코어 호출은 `Guard` 안에서, 시점(스냅샷, 이벤트) 만들기는 `SendViews` 안에서 한다. 새 진입점을 만들어도 이 둘을 거치게 한다. 무효 처리하면 로그에 재현 기록이 남는다(4장).
5. **경기를 바꾸는 일은 모두 `MatchRecord.Run` 경로로 실행하고 재현 기록에 넣는다.** 서버가 시간 초과로 대신 하는 일(턴 종료, 무작위 배치)도 그 팀의 명령으로 낸다. 그래서 `Replay` 가 서버와 같은 경기를 만든다.
6. **각 연결에는 자기 팀 시점만 보낸다.** 스냅샷은 `GetSnapshot(team)`, 이벤트는 `GetVisibleEvents(team, events)`. 상대 덫, 포격 조준 칸, 배치 단계의 상대 배치는 빠진다(숨김 규칙은 Core 의 `GameVisibility`, `GameProjection`). 상태 갱신의 차이도 그 팀 시점의 스냅샷끼리 잰다(좌석마다 `SnapshotSender`).
7. **경기 시드는 클라이언트에 보내지 않는다.** 무작위 배치 난수도 경기 시드와 따로 만든다(배치 결과로 시드를 좁히지 못하게).
8. **참가와 입장은 버전과 설정이 같을 때만 받는다.** `JoinMatchMessage` 와 `EnterGameMessage` 의 `ProtocolVersion` 과 `ConfigHash` 가 서버와 다르면(`EntryCheck`), 또는 없거나 들어갈 수 없는 방, 없는 세션, 맞지 않는 토큰이면 연결 오류 코드(3장 "실패와 오류")를 보내고 닫는다. 자세한 이유는 서버 로그에만 남긴다.

## 3. 처리 흐름

클라이언트 한 명의 흐름: (방 목록 `/rooms` 를 보고 방을 고를 수 있다) → 로비 연결(`/ws`)로 대기방에 들어감(`RoomState` 를 받음) → 두 사람이 모두 `Ready` 하면 `GameAssigned`(세션 Id, 내 좌석 토큰)를 받고 로비 연결이 닫힘 → 인게임 연결(`/game`)로 `EnterGame` → 두 사람이 다 들어오면 `MatchStarted` 부터 경기 → 끝나면 새 로비 연결로 방 토큰을 내고(`ReturnToRoom`) 같은 방으로 돌아옴.

### 연결 하나의 입구 (`ClientEntry`)
WebSocket 접속 → 연결(`PlayerConnection`)로 감쌈 → 연결 목록에 넣음(`ConnectionRegistry`) → 첫 메시지 검사(`EntryCheck`: 로비는 `JoinMatch`, 인게임은 `EnterGame`, 둘 다 프로토콜 버전과 설정 지문) → 로비(`LobbyEntry`)나 인게임(`GameEntry`)으로 넘김 → 끝나면 보내기 큐에 남은 메시지를 보내고 닫은 뒤 목록에서 뺌.
- **연결 수 제한**: 전체 연결 수가 `MaxConnections` 에 찼으면 `ServerFull`, 같은 주소(IP)의 연결 수가 `MaxConnectionsPerAddress` 에 찼으면 `TooManyConnections` 를 보내고 닫는다. 같은 공유기 뒤의 여러 명도 같은 주소로 보인다. 주소를 모르는 연결은 전체 수만 센다.
- **첫 메시지 제한 시간**: 접속한 뒤 `HandshakeTimeout` 안에 첫 메시지가 오지 않으면 끊는다. 받기를 멈추면 WebSocket 이 바로 끊기므로 닫기 인사 없이 끊긴다(첫 메시지 뒤의 무응답 제한 `ConnectionTimeout` 도 같다).
- **리버스 프록시 뒤에 배포할 때**: 서버는 믿는 프록시가 보낸 `X-Forwarded-For` 의 주소를 클라이언트 주소로 본다(`UseForwardedHeaders`). 주소별 연결 제한과 `/status` 가 이 주소를 쓴다.
  - 같은 PC 의 프록시(루프백)는 설정 없이 믿는다. 다른 PC 의 프록시는 `Server:TrustedProxies` 에 IP 나 `주소/길이` 대역으로 넣는다. 믿지 않는 곳에서 온 이 헤더는 무시한다(주소를 속여 제한을 피하지 못하게).
  - **프록시는 반드시 `X-Forwarded-For` 를 보내야 한다.** 보내지 않으면 모든 연결이 프록시 주소로 보여, 같은 PC 의 프록시면 `/status` 가 밖에 열리고 주소별 제한(`MaxConnectionsPerAddress`)이 모든 사용자에게 합쳐 걸린다. nginx 는 기본으로 보내지 않으므로 `proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;` 를 넣는다(WebSocket 이면 `Upgrade`, `Connection` 헤더도 넘긴다).
  - 프록시를 한 단계만 믿는다(CDN 뒤의 nginx 처럼 두 단계면 `ForwardedHeadersOptions.ForwardLimit` 을 늘려야 한다).

### 로비 연결 하나 (`/ws`, `LobbyEntry.RunAsync`)
대기방에 들어감(`Matchmaker.Join`, 복귀 포함) → 방에서 `Ready` 는 `Matchmaker.SetReady` 로, `Ping` 은 `Pong`(경기 명령은 `NotReady` 로 답함) → 경기가 배정되면 서버가 닫음 → 끊기면 `Matchmaker.Leave`(그 자리를 비움).

### 대기방 (`Matchmaker`, `RoomRegistry`)
서버 안의 방 목록(`RoomRegistry`)에 대기방들이 있다. 방마다 Id(`RoomIds` 형식, 암호학적 난수), 들어온 차례대로의 자리(최대 2, `RoomSeat`), 경기 중이면 배정한 세션 Id 가 있다. 방은 모두 열려 있다(종류, 잠금, 숨김 없음). 모든 처리는 `Matchmaker` 잠금 하나로 차례로 한다.
- **들어가기**: 빠른 입장(`MatchMode.Quick`)은 들어갈 수 있는 방(경기 중이 아니고 자리가 남은 방) 중 가장 오래된 곳에 들어가고, 없으면 방을 만든다. 방 만들기(`CreateRoom`)는 늘 새 방을 만든다. 방 입장(`JoinRoom`)은 그 Id 의 방에 들어간다(없으면 `RoomNotFound`, 찼거나 경기 중이면 `RoomFull`).
- **방 상태**: 방이 바뀔 때마다(들어옴, 나감, 준비, 경기가 끝남, 복귀) 방에 있는 사람마다 `RoomStateMessage`(자리, 준비, 방에 있는지, 내 자리, 내 방 토큰)를 보낸다.
- **준비와 경기 배정**: 새 사람이 들어오면 모두의 준비가 풀린다. 두 사람이 모두 방에 있고 준비하면 `GameHost.TryCreate` 로 세션을 만들고, 첫 자리부터 Player1, Player2 좌석 토큰을 `GameAssignedMessage` 로 보낸 뒤 로비 연결을 닫는다. 준비는 풀리고, 방과 자리는 남는다(연결만 떨어진다).
- **경기 뒤 복귀**: 세션이 끝나면(`GameHost.SessionEnded`, 입장 시간 초과로 취소된 것 포함) 방은 자리 주인이 돌아오기를 기다린다. 클라이언트는 새 로비 연결로 `ReturnToRoom`(방 Id, 방 토큰)을 보내 그 자리에 다시 앉는다. 그 자리에 앞 연결이 남아 있으면 새 연결이 넘겨받는다. `ReturnTimeout` 안에 돌아오지 않은 자리는 비운다. 기다리는 동안 그 자리는 찬 자리라 새 사람이 들어오지 않는다. 맞지 않는 토큰이나 비워진 자리면 `RoomNotFound` 다.
- **나가기**: 방에 있는 연결이 끊기면 그 자리를 비운다(대기방 재접속은 없다). 자리가 모두 빠지면 방과 방 Id 가 사라진다.
- **방 목록**(`/rooms`, HTTP GET): 로비 연결 없이 `Matchmaker.ListRooms` 의 답(`RoomListResponse`)을 JSON 으로 준다. 방마다 Id, 인원, 자리 수, 경기 중인지, 들어갈 수 있는지(`Room.CanEnter`)만 싣고 닉네임은 싣지 않는다(누구나 본다). 들어갈 수 있는 방이 먼저, 그 안에서는 오래된 방이 먼저이고 `RoomListLimit` 개까지다. 클라이언트는 고른 방에 방 입장(`JoinRoom`)으로 들어온다. 웹 빌드가 다른 주소에서 부르므로 이 경로만 CORS 를 열고(GET, 모든 주소), 캐시하지 않게 한다(`no-store`). 요청 수 제한은 아직 없다. 필요해지면 ASP.NET 의 엔드포인트별 제한(`RequireRateLimiting`)을 이 경로와 접속 지점에 붙인다.
- **닉네임과 PlayerId**: 계정은 없다. 참가할 때 닉네임을 검사하고(`Nicknames`, 맞지 않으면 `InvalidNickname`), 플레이어 키로 PlayerId 를 정한다(`PlayerIds`). 같은 키면 서버를 다시 켜기 전까지 같은 ID 이고, 키가 없거나 틀리면 이번 참가에만 쓰는 ID 다. 둘은 자리에 남아 세션의 좌석으로 넘어가고(`PlayerProfile`), 세션이 `MatchStarted` 의 `Players` 로 양쪽에 알린다. 방에 돌아올 때는 자리에 남은 플레이어를 그대로 쓴다.
- **서버가 가득 참(서버 자리 대기열)**: 세션 수가 `MaxSessions` 에 차서 세션을 만들 수 없으면 준비를 마친 방을 대기열(`RoomRegistry.SessionQueue`) 맨 뒤에 세우고(경고 로그), 방 상태의 `SessionQueuePosition`(1 이 다음 차례)으로 순번을 알린다. 대기열에 먼저 선 방이 있으면 새로 준비한 방은 세션을 만들어 보지 않고 뒤에 선다(새치기 없음). 다른 세션이 끝나면(`SessionEnded`) 맨 앞부터 세션이 만들어지는 만큼 배정한다. 준비를 풀거나 나가면 대기열에서 빠지고, 순번이 바뀐 방들에 방 상태를 다시 보낸다. 기다리는 시간에 제한은 없고 아무도 거절하지 않는다.
- **배정 뒤 들어오지 않음**: 한쪽이 인게임 연결을 열지 못하면, 들어온 쪽은 `EnterTimeout` 동안 기다린 뒤 `MatchCancelled` 를 받고 둘 다 방으로 돌아온다.
- **잠금 순서**: 경기 종료 알림(`SessionEnded`)은 끝나는 세션의 잠금 안에서 온다. 그래서 순서는 세션 → `Matchmaker` → `GameHost` 이고, `Matchmaker` 잠금 안에서는 세션을 부르지 않는다.

### 인게임 연결 하나 (`/game`, `GameEntry.RunAsync`)
`GameHost.Enter(세션 Id, 토큰)`(맞지 않으면 이유를 보내고 닫음) → 메시지 루프(`SeatMessages`: `Ping` 은 `Pong`, 명령과 `Resync` 는 좌석으로) → 끊기면 좌석에서 나간다.

### 세션 하나 (`GameSession`)
- **단계**: 입장 대기(`WaitingForPlayers`) → 경기 중(`Running`, 배치와 전투) → 끝(`Ended`). 끝나면 앉은 연결을 닫고 `GameHost` 목록에서 빠진다(`SessionEnded` 로 알림).
- **입장**: 두 좌석이 모두 들어오면 경기 시작(`MatchStarted`)을 보내고 배치 시간을 잰다. 그 전의 명령에는 `NotReady` 로 답한다. 입장 전에 나가면 좌석만 비고 다시 들어올 수 있다. 좌석에 앞 연결이 남아 있어도 같은 토큰의 새 연결이 넘겨받고 앞 연결은 닫는다(망이 바뀌면 서버가 앞 연결을 끊긴 것으로 보기까지 무응답 제한만큼 걸린다. 그동안 거절하면 재접속이 실패한다). `EnterTimeout` 안에 다 들어오지 않으면 경기를 시작하지 않고 취소한다(코어 경기는 건드리지 않는다).
- **명령**(`HandleAsync`): 요청 번호 확인 → `Guard(Apply)` → 바뀐 상태를 양쪽에 보냄(`BroadcastUpdate`) → 보낸 쪽에 결과(`CommandResult`). 상태가 결과보다 먼저 가야 보낸 쪽이 결과를 받을 때 이미 새 상태로 그려져 있다.
- **요청 번호**: 같은 번호가 다시 오면 실행하지 않고 저장해 둔 결과를 다시 보내고, 더 작은 번호는 무시한다. 좌석에 새 연결이 앉으면(재접속) 1부터 다시 센다.
- **상태 갱신의 차이**: 좌석마다 마지막으로 보낸 스냅샷(`SnapshotSender`)을 들고, 상태 갱신(`StateUpdate`)에는 그것과의 차이와 해시를 싣는다. 경기 시작과 재입장의 `MatchStarted`(전체)가 기준이다. 끊긴 좌석의 몫도 만들지만 보내지 않고, 돌아오면 `MatchStarted` 로 기준을 다시 잡는다. 클라이언트가 적용한 결과가 해시와 달라 `Resync`(`ResyncAsync`)를 보내면 그 좌석에만 이벤트 없이 전체 스냅샷을 보내고 경고 로그를 남긴다(차이 계산의 버그 신호). 경기 전과 끝난 뒤에는 답하지 않는다.
- **턴 시간 초과**(`TurnTime`, 기본 `OnlineMatch.TurnTimeSeconds`): 그 팀 대신 턴 종료 명령을 낸다.
- **배치 시간 초과**(`SetupTime`, 기본 `OnlineMatch.SetupTimeSeconds`): 아직 배치하지 않은 팀 대신 무작위 배치 명령을 낸다(`OnlineMatch.RandomPlacement`).
- **끊김과 재접속**(`LeaveAsync`, `Enter`): 끊기면 재접속 유예(`ReconnectGrace`) 동안 좌석을 비워 두고, 남은 쪽에 `OpponentConnection`(끊김, 남은 유예)을 보낸다. 유예가 지나도 돌아오지 않으면 끊김으로 끝낸다. 전투 중이면 남은 쪽 승리, 배치 단계면 승자 없이 끝낸다. 유예 안에 같은 토큰으로 들어오면 그 좌석에 다시 앉히고 그 연결에만 지금 상태(`MatchStarted`)를 보낸 뒤 남은 쪽에 `OpponentConnection`(돌아옴)을 보낸다. 상대도 끊겨 있으면 돌아온 쪽에 그 사실을 보낸다. 끊긴 동안에도 턴 시간은 흐른다(일부러 끊어 시간을 끌지 못하게). 유예가 0 이면 끊기는 즉시 끝낸다.
- **경기 종료**: 마지막 상태를 보낸 뒤 앉은 연결을 닫는다. 클라이언트는 받은 상태로 종료를 알고 있으므로 끊김 안내를 띄우지 않는다.
- **무효 처리**: 명령이나 시간 초과, 끊김을 처리하다 코어 예외가 나면 종료 이벤트(`GameEndReason.Aborted`)를 보내고(명령이면 결과는 `GameOver`), 세션을 끝낼 때(`EndIfOver`) 그 뒤에 `MatchAborted` 오류를 보낸다. 시점을 만들지 못한 경우는 종료 이벤트도 보낼 수 없어 `MatchAborted` 오류만 보내고 닫는다.
- **끝난 뒤 도착한 명령**: 닫히는 중인 연결이 늦게 보낸 명령은 경기에 넣지 않고 `GameOver` 결과만 보낸다(취소된 세션의 경기는 시작하지 않은 채 남아 있다).

### 서버 종료 (`Program.cs` 의 `ApplicationStopping`)
Ctrl+C 등으로 서버를 끄면 연결이 끊기기 전에 아래를 차례로 한다. 이렇게 하지 않으면 서버가 연결을 끊는 순서대로 먼저 끊긴 쪽이 진다.
1. `Matchmaker.Shutdown`: 더는 참가를 받지 않고, 방을 모두 없애며 방에 있던 연결에 `Maintenance` 를 보내고 닫는다. 이 뒤에 끝나는 세션의 방 복귀는 하지 않는다.
2. `GameHost.Shutdown`: 더는 세션을 만들지 않고, 남은 세션을 모두 끝낸다(`GameSession.Shutdown`). 경기 중(배치 단계 포함)이면 승자 없는 무효 처리 이벤트(`GameEndReason.Aborted`)를 보낸 뒤 `Maintenance` 를 보낸다. 클라이언트는 이 코드로 서버 오류(`MatchAborted`)와 구분한다. 입장 대기 중이면 `Maintenance` 만 보낸다. 서버 오류가 아니므로 재현 기록은 남기지 않는다.
3. `ConnectionRegistry.Shutdown`: 더는 연결을 받지 않고, 남은 연결(첫 메시지를 아직 보내지 않은 연결, 경기 배정 뒤 아직 입장하지 않은 연결 등)에 `Maintenance` 를 보내고 닫는다. 앞 단계에서 이미 닫은 연결은 이 알림을 버린다.

### 실패와 오류
정의는 Protocol 에 두 도메인으로 있고(`Core/README.md`), 서버는 코드만 보낸다. 화면 문구는 클라이언트가 코드로 정하고, 자세한 이유는 서버 로그에만 남긴다.
- **요청 실패**(`RequestFailures`): 명령(요청 번호가 있는 메시지)에 대한 답은 언제나 `CommandResult` 이고 `Reason` 이 이 코드다. 대기방(`LobbyEntry`)이나 상대 입장 전(`GameSession`)의 명령은 `NotReady`, 끝난 경기(무효 처리 포함)의 명령은 `GameOver`.
- **연결 오류**(`ConnectionErrors`): 요청과 상관없는 알림은 `ErrorMessage.Code` 로 보낸다. 거절(`PlayerConnection.Reject`, 보내고 닫기)은 연결을 닫는 코드만 받는다.

| 연결 오류 | 보내는 곳 | 그 뒤 연결 |
|---|---|---|
| `UpdateRequired` | `EntryCheck`(첫 메시지 종류, 프로토콜 버전, 설정 지문), `Matchmaker`(모르는 참가 방식) | 닫음 |
| `ServerFull` | `ConnectionRegistry`(`MaxConnections`) | 닫음 |
| `TooManyConnections` | `ConnectionRegistry`(`MaxConnectionsPerAddress`) | 닫음 |
| `Maintenance` | 서버 종료 세 단계 모두, 종료 중에 온 접속과 참가 | 닫음 |
| `InvalidNickname` | `Matchmaker`(닉네임이 `Nicknames` 규칙에 맞지 않음) | 닫음 |
| `RoomNotFound` | `Matchmaker`(방 입장: 없는 Id. 방 복귀: 없는 방, 맞지 않는 토큰, 비워진 자리) | 닫음 |
| `RoomFull` | `Matchmaker`(방 입장: 자리가 찼거나 경기 중) | 닫음 |
| `EntryDenied` | `GameHost.Enter`, `GameSession.Enter`(없는 세션, 끝난 경기, 맞지 않는 토큰) | 닫음 |
| `MatchCancelled` | `GameSession`(`EnterTimeout` 안에 다 들어오지 않음) | 닫음 |
| `MatchAborted` | `GameSession`(코어 예외로 무효 처리. 종료 이벤트 뒤에 보낸다) | 닫음 |
| `InvalidMessage` | `LobbyEntry`, `SeatMessages`(해석할 수 없거나 지금 받을 수 없는 메시지) | 그대로 |

새 거절 사유는 맞는 코드를 골라 보낸다. 맞는 코드가 없으면 Core 에 추가하고(프로토콜 버전을 올린다) Unity 의 클라이언트에 문구를 넣는다.

### 운영 설정 (`appsettings.json` 의 `MiniChess` 절)
서버 관리자가 바꾸는 값이다. 바꾼 뒤 서버를 다시 켠다. 명령줄(`--MiniChess:GameHost:MaxSessions=200`)이나 환경 변수(`MiniChess__GameHost__MaxSessions=200`)로도 덮어쓸 수 있다.
파일에 없는 항목은 코드의 기본값을 쓰고, 없는 이름(오타)이 있으면 서버가 시작하지 않고 오류를 낸다. 시간은 `"시:분:초"` 형식이다.

| 절:항목 | 기본값 | 뜻 | 코드 |
|---|---|---|---|
| `GameHost:MaxSessions` | 100 | 동시에 둘 수 있는 세션 수(입장 대기 포함). 다 차면 준비를 마친 대기방은 서버 자리 대기열에서 순서대로 기다린다 | `GameHostOptions` |
| `Lobby:ReturnTimeout` | 30초 | 경기가 끝난 뒤(취소 포함) 대기방으로 돌아와야 하는 시간. 넘으면 돌아오지 않은 자리를 비운다 | `LobbyOptions` |
| `Lobby:RoomListLimit` | 50 | 방 목록(`/rooms`)에 싣는 방의 최대 수 | `LobbyOptions` |
| `GameSession:EnterTimeout` | 15초 | 경기를 배정한 뒤 두 사람이 인게임 연결로 다 들어와야 하는 시간. 넘으면 취소한다 | `GameSessionOptions` |
| `GameSession:ReconnectGrace` | 20초 | 경기 중 끊긴 좌석이 같은 토큰으로 돌아올 수 있는 시간. 끊긴 동안에도 턴 시간은 흐른다. 0 이면 끊기는 즉시 끝낸다 | `GameSessionOptions` |
| `Server:SendTimeout` | 10초 | 보내기 하나의 제한 시간. 넘거나 보내기 큐가 넘치면 끊는다 | `ServerOptions` |
| `Server:HandshakeTimeout` | 10초 | 접속한 뒤 첫 메시지(참가, 입장)를 보내야 하는 시간. 넘으면 끊는다 | `ServerOptions` |
| `Server:MaxConnections` | 500 | 동시에 열어 둘 수 있는 연결 수(로비와 인게임 연결 모두). 넘으면 새 연결을 거절한다 | `ServerOptions` |
| `Server:MaxConnectionsPerAddress` | 10 | 한 주소(IP)에서 동시에 열어 둘 수 있는 연결 수. 넘으면 그 주소의 새 연결을 거절한다 | `ServerOptions` |
| `Server:TrustedProxies` | 없음 | 믿을 리버스 프록시(IP 또는 `주소/길이`). 그 프록시가 보낸 `X-Forwarded-For` 를 클라이언트 주소로 본다. 같은 PC 의 프록시는 넣지 않아도 된다. 형식이 틀리면 서버가 시작하지 않는다 | `ServerOptions` |
| `Log:Folder` | `logs` | 로그 파일 폴더(서버를 켠 폴더 기준). 하루에 한 파일(`server-날짜.log`). 비우면 파일 로그를 쓰지 않는다 | `LogOptions` |
| `Log:RetainedFiles` | 14 | 남겨 둘 로그 파일 수. 넘으면 오래된 것부터 지운다 | `LogOptions` |

**운영 확인**: 서버가 도는 PC 에서 `http://localhost:5055/status` 를 열면 지금 연결 수, 대기방 수(경기 중인 방 포함), 도는 경기 수를 JSON 으로 보여 준다(`{"connections":2,"rooms":1,"sessions":0}`). 다른 PC 에서 열거나 프록시를 거쳐 오면(`X-Forwarded-For` 의 주소가 다른 PC) 404 다.

### 연결 확인과 시간 값
클라이언트와 맞아야 하는 확정 값이다. 운영 설정에 두지 않는다.
| 값 | 정의 | 뜻 |
|---|---|---|
| `ProtocolInfo.PingIntervalSeconds` | Protocol | 클라이언트가 Ping 을 보내는 간격 |
| `ProtocolInfo.ConnectionTimeoutSeconds` | Protocol | 이 시간 동안 아무것도 받지 못하면 끊긴 것으로 본다(양쪽 모두). 서버 값은 `ServerOptions.ConnectionTimeout` |
| `ProtocolInfo.MaxMessageBytes` | Protocol | 메시지 하나의 최대 크기. 넘으면 끊는다 |
| `OnlineMatch.TurnTimeSeconds`, `SetupTimeSeconds` | Protocol | 턴, 배치 제한 시간. 서버 값은 `GameSessionOptions.TurnTime`, `SetupTime` |

## 4. 로그와 재현

- 로그는 콘솔과 파일(`Log:Folder`, 하루 한 파일, `Log:RetainedFiles` 개 보관)에 같은 수준으로 남는다. 파일은 백그라운드로 써서 잠금 안의 로그가 디스크를 기다리지 않는다(밀린 로그가 넘치면 버린다). 콘솔(특히 Windows)은 느리므로 운영에서 부하가 크면 `Logging:Console:LogLevel:Default` 를 `Warning` 으로 올리고 파일을 본다.
- 한 줄 로그에 접속/끊김, 방 만들기와 들어가기와 나가기(그때 방 수), 경기 배정, 세션 생성과 종료(그때 도는 세션 수), 방 복귀와 돌아오지 않아 비운 자리, 입장, 명령 결과, 시간 초과, 서버 종료가 남는다. 세션 수가 다 차서 세션을 만들지 못하면 경고(`Session refused: ...`, `Room ... is ready but no session is free`), 연결을 거절하면 경고(`rejected: {코드} ({이유})`)가 남는다. 메시지 본문까지 보려면 `appsettings` 의 `Logging:LogLevel` 에 `"MiniChess.Server.Connections": "Debug"` 를 넣는다(좌석 토큰, 방 토큰, 플레이어 키 값은 가려진다). 참가, 방, 세션 생성과 입장 줄에는 플레이어가 `닉네임#PlayerId` 로 남는다(둘 다 공개 값).
- 무효 처리하면 오류 로그에 `seed=... replay={...}` 가 남는다. `replay` 값을 `MatchRecord.Replay(json, GameSessionOptions.CreateGame)`(기본 `OnlineMatch.Create`)에 넣으면 같은 경기를 같은 순서로 다시 진행해 같은 예외를 낸다. 테스트로 옮겨 원인을 찾는다(`GameSessionTests.CoreException_AbortsTheMatch_AndLogsAReplayThatReproducesIt` 참고).
- 통합 테스트(`ServerFactory`)는 경고 이상만 로그에 남긴다. 거절 테스트의 경고 몇 줄은 정상이다.

## 5. 작업별 체크리스트

### Core 갱신
1. Core 저장소에서 고치고 push 한다(이 저장소의 `Core/` 에서 고치지 않는다).
2. 이 저장소와 Unity 저장소의 서브모듈 포인터를 같은 Core 커밋으로 올린다. 버전이나 설정 지문이 다르면 클라이언트가 참가하지 못한다.
3. `dotnet test MiniChess.Server.sln` 으로 확인한다. 포인터 커밋 메시지는 `chore(Core): 클라이언트와 코어 <sha> 동기화 (요약)`.

### 세션의 처리 추가와 변경
- 경기를 바꾸는 새 처리는 잠금 안에서 `Guard` 로 감싸고, 코어 호출은 `Apply`(재현 기록)로 한다. 시점 메시지는 `SendViews` 로 보낸다. 끝났을 수 있는 처리 뒤에는 `EndIfOver` 를 부른다.
- 새 시간 제한은 `TimeProvider` 타이머로 만들고 `Fire` 로 처리를 시작한다(예외가 로그에 남는다). 늦게 도착한 타이머가 지난 일을 하지 않게 턴 번호나 차례로 확인한다.
- `GameSessionTests` 에 단위 테스트를 넣는다. 시간은 `FakeTimeProvider.Advance` 로 넘긴다.
- 클라이언트가 받는 메시지나 그 순서를 바꾸면 Unity 저장소의 `OnlineMatchClient` 도 같이 본다(특히 연결이 닫히는 순간: 클라이언트는 닫히기 전에 받은 상태와 오류로 안내를 정한다). WebSocket 흐름은 `MatchFlowTests` 에서 확인한다.

### 운영 설정 추가
1. 그 값을 쓰는 설정 클래스(`GameHostOptions`, `GameSessionOptions`, `LobbyOptions`, `ServerOptions`, `LogOptions`)에 속성과 기본값을 넣는다. 새 클래스면 `Program.cs` 에서 `Settings<T>(services, "절 이름")` 으로 등록한다.
2. `appsettings.json` 의 `MiniChess` 절에 같은 이름으로 넣고 한 줄 설명을 단다. 기본값과 같은 값으로 둔다.
3. 3장 "운영 설정" 표에 넣는다. 클라이언트와 맞아야 하는 값(프로토콜, 규칙)은 운영 설정에 두지 않는다.

## 6. 이 문서를 고쳐야 할 때

- 파일을 추가, 삭제, 이름 변경했을 때(1장)
- 2장의 규칙이 바뀌었을 때(잠금, 계층 의존, 토큰, 예외 처리, 재현 기록, 시점, 참가 검사)
- 연결이나 세션의 처리 순서, 서버 종료 처리, 실패와 오류를 보내는 곳, 운영 설정 항목, 시간 값의 위치가 바뀌었을 때(3장)
- 로그 형식이나 재현 방법이 바뀌었을 때(4장)
