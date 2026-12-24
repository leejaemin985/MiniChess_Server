# MiniChess Server

미니체스 온라인 대전 서버다. ASP.NET Core(net8.0) WebSocket 으로 클라이언트를 받아 로비의 두 자리 대기방에 넣고, 방의 두 사람이 모두 준비하면 인게임 세션을 배정한다. 클라이언트는 배정받은 세션에 인게임 연결로 따로 들어가 경기를 하고, 끝나면 같은 대기방으로 돌아온다.
경기 규칙과 메시지 형식은 직접 갖지 않고 `Core/` 서브모듈(`MiniChess_Core`)의 `MiniChess.Core` 와 `MiniChess.Protocol` 을 쓴다.
계정과 로그인은 MySQL 사용자 DB 에 둔다(4장 "사용자 DB"). 서버는 이 DB 없이는 시작하지 않는다.

이 문서는 코드를 처음 읽는 사람(AI 포함)이 어디를 보면 되는지 빠르게 찾게 하는 지도다. 흐름의 뼈대와 볼 곳만 적는다.
세부 규칙은 각 타입의 요약 주석과 테스트가 기준이다. 문서와 코드가 다르면 코드가 맞고, 이 문서를 고친다.
규칙 엔진과 프로토콜은 `Core/README.md`, 게임 규칙과 기획 결정은 `Core/GAME_DESIGN.md` 를 본다.

## 1. 저장소 구성

서버는 세 계층과 그 옆의 사용자 계층이고, 계층마다 폴더가 따로 있다. 의존은 위에서 아래 한 방향이다. 사용자 계층은 호스트(진입)가 쓰고, 로비와 인게임을 모른다.

| 계층 | 하는 일 | 위치 |
|---|---|---|
| 진입 | 접속을 받아 연결 수를 제한하고 첫 메시지를 검사(버전, 설정 지문)한 뒤, 연결마다 로비나 인게임의 메시지 루프를 돈다 | `src/MiniChess.Server/` 의 `Program.cs`, `Entry/`, `Connections/` |
| 로비 | 대기방(빠른 입장, 방 만들기, 방 Id 로 입장, 경기 뒤 복귀)과 준비. 두 사람이 준비하면 인게임 세션을 만들어 배정한다 | `src/MiniChess.Server/Lobby/` |
| 인게임 | 경기 세션. 좌석 토큰으로 들어온 연결만 받아 경기를 진행한다. 로비와 ASP.NET 을 모른다 | `src/MiniChess.Server.Game/`(별도 라이브러리) |
| 사용자 | 계정, 아이디/비밀번호와 게스트 로그인, 비밀번호 해시, 접속 토큰과 그 저장(MySQL, EF Core). ASP.NET, 로비, 인게임을 모른다 | `src/MiniChess.Server.Users/`(별도 라이브러리) |

### 폴더 지도

| 폴더 | 책임 | 먼저 볼 타입 |
|---|---|---|
| `src/MiniChess.Server/` | 진입점과 운영 설정. 끝점(`/ws`, `/game`, `/rooms`, `/status`, 계정 API 는 `Accounts/`), 프록시가 보낸 클라이언트 주소, 콘솔과 파일 로그, 비밀 설정 파일(`.env`) 읽기, 사용자 DB 연결과 시작 때의 마이그레이션, 서버 종료 순서 | `Program.cs`, `appsettings.json`, `ServerOptions`, `LogOptions`, `EnvFile`, `UsersMigration` |
| `src/MiniChess.Server/Entry/` | 연결 하나의 입구와 수명. 연결 목록(연결 수 제한), 첫 메시지 검사, 로비 연결과 인게임 연결의 메시지 루프 | `ClientEntry`, `EntryCheck`, `ConnectionRegistry`, `LobbyEntry`, `GameEntry`, `SeatMessages` |
| `src/MiniChess.Server/Connections/` | WebSocket 연결 하나: 받기(무응답 제한), 보내기 큐, Debug 로그의 비밀 값 가림. 대기방과 세션에는 `IGameClient` 로 넘어간다 | `PlayerConnection` |
| `src/MiniChess.Server/Lobby/` | 대기방 규칙, 방 목록과 서버 자리 대기열 | `Matchmaker`, `RoomRegistry`, `Room`(`RoomSeat`), `LobbyOptions` |
| `src/MiniChess.Server/Accounts/` | 계정 HTTP API(아이디/비밀번호와 게스트의 계정 만들기와 로그인, 내 계정, 닉네임 바꾸기): 본문 읽기, 실패 코드, CORS, 계정 만들기와 비밀번호 로그인의 주소별 속도 제한. 만료된 접속 토큰의 주기적 정리 | `AccountEndpoints`, `AccessTokenCleanup` |
| `src/MiniChess.Server.Game/` | 세션 목록과 세션 하나(입장, 명령, 시간 초과, 끊김과 재접속, 무효 처리), 재현 기록, 좌석 토큰 | `GameHost`, `GameSession`, `GameSeat`(`EnterResult`, `GameSessionTicket`, `SeatTicket`), `MatchRecord`, `SessionToken`, `IGameClient`, `GameSessionOptions` |
| `src/MiniChess.Server.Users/` | 계정 만들기(로그인까지), 아이디/비밀번호와 게스트 로그인, 비밀번호 해시, 접속 토큰으로 계정 찾기(쓰는 동안 만료 미루기)와 만료된 토큰 지우기, 닉네임 바꾸기. DB 표(`UsersDbContext`)와 마이그레이션(`Migrations/`, 도구가 만든 파일) | `IAccounts`, `AccountService`, `PasswordHasher`, `UsersDbContext`, `UsersDatabase`, `AccountInfo`(`AccessGrant`, `GuestSignUp`, `AccessTokenCheck`), `Secrets`, `UsersOptions` |
| `tests/` | 세 테스트 프로젝트. 아래 6장 "테스트 지도" | |
| `.config/dotnet-tools.json` | 마이그레이션 도구(`dotnet ef`). `dotnet tool restore` 로 받는다 | |
| `Core/` | 서브모듈(`MiniChess_Core`). 이 저장소에서 고치지 않는다 | |
| `StartServer.bat` | 같은 네트워크(LAN)에서 열기. 포트 5055, 주소 `ws://<이 PC IP>:5055/ws` | |
| `.env.example` | 개발 PC 의 비밀 설정 파일(`.env`)의 틀. `.env` 로 복사해 채운다(4장 "사용자 DB") | |

- 확인: `dotnet test MiniChess.Server.sln`(세 테스트 프로젝트). 사용자 DB 테스트는 MySQL 이 있어야 돈다(4장 "사용자 DB"). `StartServer.bat` 으로 서버를 켜 둔 동안은 `src/MiniChess.Server/bin` 이 잠기므로, 테스트 프로젝트마다 `-o artifacts/<이름>`(git 제외 폴더)으로 빌드하고 돌린다. `.env` 는 빌드 폴더에서 위로 찾으므로 저장소 밖에 빌드하면 찾지 못한다.
- main 에 push 하거나 PR 을 올리면 GitHub Actions(`.github/workflows/ci.yml`)가 서브모듈까지 받고 MySQL 컨테이너를 띄워 빌드와 테스트를 돌리며, 빌드 경고도 실패로 본다.
- 클라이언트 쪽 짝은 Unity 저장소(`MiniChess_unity`)의 `Assets/Scripts/Client/Logic/Network/`(`OnlineMatchClient`, `ServerConnection`, Unity 없이 테스트한다)와 `Assets/Scripts/Client/Network/RoomListClient` 다.

### 처음 읽는 순서
1. `Program.cs`: 끝점, 설정 등록, 서버 종료 순서.
2. `Entry/ClientEntry` → `EntryCheck` → `LobbyEntry` 와 `GameEntry`: 연결 하나가 어디로 가는지.
3. `Lobby/Matchmaker`: 대기방 규칙이 요약 주석에 모여 있다. `Room`, `RoomRegistry` 는 그 자료다.
4. `MiniChess.Server.Game/GameHost` → `GameSession`: 경기 진행 규칙이 `GameSession` 요약 주석에 모여 있다.
5. `Accounts/AccountEndpoints` → `MiniChess.Server.Users/AccountService` → `UsersDbContext`: HTTP API 의 규칙은 `AccountEndpoints`, 계정과 로그인 규칙은 `AccountService`, 표의 모양은 `UsersDbContext` 요약 주석에 있다.
6. 테스트로 흐름 보기: `MatchFlowTests`(WebSocket 으로 대기방부터 경기와 복귀까지), `MatchmakerTests`, `GameSessionTests`.

### 이름이 헷갈리는 것
- **경기, 세션, 방**: 경기는 Core 의 `GameController` 하나다. 세션(`GameSession`)은 서버에서 경기 하나를 돌리는 단위(좌석, 시간 제한, 재현 기록)이고 세션 Id 로 찾는다. 방(`Room`)은 로비의 두 자리 대기방이고, 경기가 끝나면 같은 방으로 돌아와 다음 경기를 한다.
- **자리와 좌석**: 자리(`RoomSeat`)는 대기방의 자리, 좌석(`GameSession` 안의 `Seat`, 밖으로는 `GameSeat`)은 세션의 팀 자리다. 방의 첫 자리가 Player1 좌석이 된다.
- **토큰과 키**: 좌석 토큰(메시지 필드와 서버 타입 이름이 `SessionToken`), 방 토큰(`RoomToken`, 같은 `SessionToken` 타입), 비밀번호 페퍼(비밀번호 해시에 섞는 서버 비밀 키. 설정 `PasswordPeppers` 에만 있다), 게스트 키(계정에 로그인하는 오래 쓰는 비밀. HTTP 로만 오간다), 접속 토큰(로그인으로 받는 만료 있는 비밀. 로비 참가의 `JoinMatch.AccessToken` 과 내 계정 API 의 `Authorization: Bearer`). 모두 비밀이다(2장 3). 세션 Id, 방 Id, PlayerId, 닉네임은 공개 값이다.
- **계정 Id 와 PlayerId**: 계정 Id(`AccountInfo.Id`)는 DB 안의 키라 서버 안에서만 쓴다. 클라이언트와 로그에는 PlayerId 와 닉네임을 쓴다. PlayerId 의 형식은 Protocol 의 `PlayerIds` 이고 계정을 만들 때 정해 바뀌지 않는다.
- **`Match` 가 붙은 이름**: 프로토콜에서 온 이름이라 계층과 상관없다. `JoinMatch`, `MatchMode` 는 로비 참가이고, `MatchStarted`, `MatchCancelled`, `MatchAborted`, `MatchRecord` 는 인게임이다.
- **목록 셋**: `ConnectionRegistry`(열린 연결, 진입), `RoomRegistry`(대기방, 로비. `Matchmaker` 가 가진다), `GameHost`(세션, 인게임).
- **Entry 와 Enter**: `ClientEntry` 는 모든 연결의 입구이고, `LobbyEntry` 와 `GameEntry` 는 로비 연결과 인게임 연결 하나의 수명이다. `EnterGame` 은 인게임 입장 메시지, `GameHost.Enter` 는 토큰으로 좌석에 앉히는 일이다.
- **거절과 요청 실패**: 거절(`Refusal`)은 연결을 닫는 연결 오류 코드와 로그용 설명이다. 요청 실패(`RequestFailures`)는 명령 하나의 실패이고 연결은 그대로다(4장 "실패와 오류").

## 2. 깨면 안 되는 규칙

1. **경기 상태는 `GameSession` 만 바꾸고, 세션 잠금 안에서 한 번에 하나씩 바꾼다.** 입장, 명령, 시간 초과, 끊김이 동시에 와도 차례로 처리된다. 잠금 안에서는 네트워크를 기다리지 않는다(`IGameClient.Send` 는 큐에 넣기만 한다). 잠금 전체는 3장.
2. **인게임(`MiniChess.Server.Game`)은 로비와 호스트를 모른다.** 이 라이브러리는 Core 만 참조한다. 연결은 `IGameClient`, 시간은 `TimeProvider` 로만 다룬다. 밖에서는 `GameHost` 와 `GameSeat` 으로만 세션을 다룬다.
3. **좌석에는 토큰으로만 들어간다.** 토큰을 가진 연결이 그 좌석(팀)의 주인이다. 토큰은 배정받은 사람에게만 보낸다(`GameAssigned`). 방 토큰도 그 자리의 사람에게만 보낸다(`RoomState`). 좌석 토큰, 방 토큰, 비밀번호, 게스트 키, 접속 토큰 값은 로그에 남기지 않는다(`SessionToken`, `GameSessionTicket`, `GuestSignUp`, `AccessGrant` 의 `ToString` 은 값을 숨기고, 연결의 메시지 본문 Debug 로그도 이 값들을 가린다). 로그인에 실패한 아이디도 남기지 않는다(비밀번호를 아이디 칸에 넣었을 수 있다). 게스트 키와 접속 토큰은 DB 에도 해시로만 둔다(`Secrets`). 비밀번호는 느린 해시(`PasswordHasher`)로만 두고, 페퍼는 DB 에 두지 않는다.
4. **코어 예외는 경기 무효로 바꾼다.** 경기를 바꾸는 코어 호출은 `Guard` 안에서, 시점(스냅샷, 이벤트) 만들기는 `SendViews` 안에서 한다. 새 진입점을 만들어도 이 둘을 거치게 한다. 무효 처리하면 로그에 재현 기록이 남는다(5장).
5. **경기를 바꾸는 일은 모두 `MatchRecord.Run` 경로로 실행하고 재현 기록에 넣는다.** 서버가 시간 초과로 대신 하는 일(턴 종료, 무작위 배치)도 그 팀의 명령으로 낸다. 그래서 `Replay` 가 서버와 같은 경기를 만든다.
6. **각 연결에는 자기 팀 시점만 보낸다.** 스냅샷은 `GetSnapshot(team)`, 이벤트는 `GetVisibleEvents(team, events)` 로 만든다. 무엇을 숨기는지는 Core(`GameVisibility`, `GameProjection`)가 정한다. 상태 갱신의 차이도 그 팀 시점의 스냅샷끼리 잰다(좌석마다 `SnapshotSender`).
7. **경기 시드는 클라이언트에 보내지 않는다.** 무작위 배치 난수도 경기 시드와 따로 만든다(배치 결과로 시드를 좁히지 못하게).
8. **참가와 입장은 버전과 설정이 같을 때만 받는다.** `JoinMatchMessage` 와 `EnterGameMessage` 의 `ProtocolVersion` 과 `ConfigHash` 가 서버와 다르면(`EntryCheck`), 또는 없거나 들어갈 수 없는 방, 없는 세션, 맞지 않는 토큰이면 연결 오류 코드를 보내고 닫는다. 자세한 이유는 서버 로그에만 남긴다.
   로비 참가는 로그인한 계정으로만 한다. `LobbyEntry` 가 대기방 잠금 밖에서 접속 토큰의 계정을 찾아 `Matchmaker.Join` 에 넘기고(`PlayerProfile`), 없으면 `LoginRequired`, 다른 곳의 로그인으로 무효가 된 토큰이면 `LoggedInElsewhere` 로 닫는다. 대기방과 세션은 계정을 닉네임과 PlayerId 로만 안다.
   한 계정은 한 곳에서만 로그인한다. 로그인하면 `IAccounts` 가 그 계정의 앞 토큰을 무효로 하고, 로그인 API 가 그 계정이 대기방에 붙어 있던 연결과 경기 연결을 닫는다(`Matchmaker.SignOut`, `GameHost.SignOut`). 경기 좌석은 토큰을 새로 만들어 재접속 유예 동안 비워 두고, 새 로그인이 경기 다시 들어가기(`Rejoin`)로 이어받는다.
9. **대기방은 `Matchmaker` 잠금 안에서만 바꾼다.** 자리, 자리의 연결, 배정한 세션은 `RoomRegistry` 를 거쳐 바꾼다(찾기 목록을 같이 고친다). 방이 바뀌면 방에 있는 사람에게 방 상태를 보낸다.
10. **사용자 계층(`MiniChess.Server.Users`)은 로비, 인게임, ASP.NET 을 모른다.** 이 라이브러리는 Protocol 만 참조한다. DB 는 이 라이브러리만 다루고, 밖에는 `IAccounts` 와 `AccountInfo` 같은 결과만 내보낸다(EF 의 표 타입은 `internal`). 서버는 `IAccounts` 로만 부른다(서버 테스트가 메모리 가짜로 바꾼다).

## 3. 동시성과 잠금

연결마다, 타이머마다 다른 스레드에서 들어온다. 상태를 가진 곳마다 잠금이 하나 있다.

| 잠금 | 지키는 것 |
|---|---|
| `GameSession._lock`(세션마다, `SemaphoreSlim`) | 그 경기의 모든 것(코어 경기, 좌석, 타이머, 재현 기록) |
| `Matchmaker._gate` | 대기방 전부(`RoomRegistry`, 방과 자리, 서버 자리 대기열) |
| `GameHost._gate` | 세션 추가와 종료 시작(세션 수 제한). 세션 찾기는 동시 사전이라 잠그지 않는다 |
| `ConnectionRegistry._gate` | 열린 연결 목록과 주소별 연결 수 |

- **순서**: 세션 → `Matchmaker` → `GameHost`. 경기 종료 알림(`GameHost.SessionEnded`)이 끝나는 세션의 잠금 안에서 오고, `Matchmaker` 는 잠금 안에서 `GameHost.TryCreate` 를 부르기 때문이다. 그래서 `Matchmaker` 잠금 안에서는 세션을 부르지 않는다(경기 다시 들어가기의 좌석 찾기 `GameHost.SeatOf` 는 `Matchmaker.Join` 이 잠금에 들어가기 전에 한다). `ConnectionRegistry` 는 잠금 안에서 다른 잠금을 잡지 않는다.
- **들어오는 곳**: 연결마다 메시지 루프 하나(`LobbyEntry`, `GameEntry`. 한 연결의 메시지는 차례로 처리된다), 타이머(세션의 입장, 턴, 재접속 시간과 대기방의 복귀 시간), 연결마다 보내기 루프(`PlayerConnection`, 잠그는 것 없음), HTTP 요청(`/rooms`, `/status`, 계정 API), 주기 작업(만료된 접속 토큰 정리 `AccessTokenCleanup`, 잠그는 것 없음), 서버 종료(`ApplicationStopping`).
- **잠금 안에서 하지 않는 것**: 네트워크 기다리기(보내기는 큐에 넣기만 한다), DB 부르기(`IAccounts`), 다른 세션 부르기. DB 가 필요한 일은 잠금에 들어가기 전에 끝내 두거나(로비 참가의 계정 찾기는 `LobbyEntry` 가 `Matchmaker.Join` 전에 한다), 잠금 밖에서 처리한다.
- **사용자 DB**: `AccountService` 는 호출마다 DB 컨텍스트를 새로 만들어 잠금 없이 여러 스레드에서 부른다. 같은 계정을 동시에 바꾸는 일의 순서는 DB 가 정한다(같은 계정의 로그인은 계정 줄을 잠가 차례로 한다). 계정 API(`AccountEndpoints`)는 DB 를 기다리는 동안 서버의 잠금을 잡지 않고, 로그인을 마친 뒤 그 계정의 대기방 연결과 경기 연결을 닫을 때(`Matchmaker.SignOut`, `GameHost.SignOut`)만 `Matchmaker` 잠금과 세션 잠금을 차례로 잡는다(둘을 겹쳐 잡지 않는다).
- **늦게 온 타이머**: 타이머가 잠금을 기다리는 사이에 상황이 바뀌었을 수 있다. 처리 전에 그 일이 아직 유효한지 본다(턴 번호, 재접속 차례, 방이 아직 목록에 있는지).
- **시간**: 모든 시간은 `TimeProvider` 로 잰다. 단위 테스트는 `FakeTimeProvider.Advance` 로 시간을 넘긴다.

## 4. 처리 흐름

클라이언트 한 명의 흐름: 계정 API 로 로그인(처음이면 아이디/비밀번호 계정 만들기, 그 뒤에는 아이디/비밀번호로 로그인. 게스트는 게스트 키)해 접속 토큰을 받음 → (방 목록 `/rooms` 를 보고 방을 고를 수 있다) → 로비 연결(`/ws`)로 접속 토큰을 내고 대기방에 들어감(`RoomState` 를 받음) → 두 사람이 모두 `Ready` 하면 `GameAssigned`(세션 Id, 내 좌석 토큰)를 받고 로비 연결이 닫힘(서버의 세션 수가 다 찼으면 대기 순번을 받으며 기다림) → 인게임 연결(`/game`)로 `EnterGame` → 두 사람이 다 들어오면 `MatchStarted` 부터 경기 → 끝나면 새 로비 연결로 방 토큰을 내고(`ReturnToRoom`) 같은 방으로 돌아옴. 경기 중에 같은 계정으로 다른 곳에서 로그인하면 앞 연결은 `LoggedInElsewhere` 로 닫히고, 새 로그인은 로그인 답의 `RejoinSecondsLeft` 를 보고 로비 연결로 `Rejoin` 을 보내 `RoomState` 와 `GameAssigned` 를 받은 뒤 같은 경기에 들어감.

### 연결 하나 (`ClientEntry`)
WebSocket 접속 → `PlayerConnection` 으로 감쌈 → 연결 목록에 넣음(`ConnectionRegistry`: `MaxConnections`, `MaxConnectionsPerAddress`) → 첫 메시지 검사(`EntryCheck`: 로비는 `JoinMatch`, 인게임은 `EnterGame`. `HandshakeTimeout` 안에 와야 한다) → `LobbyEntry` 나 `GameEntry` 의 메시지 루프 → 끝나면 보내기 큐에 남은 메시지를 보내고 닫은 뒤 목록에서 뺌.
- 같은 공유기 뒤의 여러 명도 같은 주소로 보인다. 주소를 모르는 연결은 전체 수만 센다.
- 제한 시간(첫 메시지, 무응답 `ConnectionTimeout`)에 걸리면 받기를 멈추는 순간 WebSocket 이 끊기므로 닫기 인사 없이 끊긴다.

### 리버스 프록시 뒤에 배포할 때
서버는 믿는 프록시가 보낸 `X-Forwarded-For` 의 주소를 클라이언트 주소로 본다(`UseForwardedHeaders`). 주소별 연결 제한과 `/status` 가 이 주소를 쓴다.
- 같은 PC 의 프록시(루프백)는 설정 없이 믿는다. 다른 PC 의 프록시는 `Server:TrustedProxies` 에 IP 나 `주소/길이` 대역으로 넣는다. 믿지 않는 곳에서 온 이 헤더는 무시한다(주소를 속여 제한을 피하지 못하게).
- **프록시는 반드시 `X-Forwarded-For` 를 보내야 한다.** 보내지 않으면 모든 연결이 프록시 주소로 보여, 같은 PC 의 프록시면 `/status` 가 밖에 열리고 주소별 제한(`MaxConnectionsPerAddress`)이 모든 사용자에게 합쳐 걸린다. nginx 는 기본으로 보내지 않으므로 `proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;` 를 넣는다(WebSocket 이면 `Upgrade`, `Connection` 헤더도 넘긴다).
- 프록시를 한 단계만 믿는다(CDN 뒤의 nginx 처럼 두 단계면 `ForwardedHeadersOptions.ForwardLimit` 을 늘려야 한다).

### 대기방 (`LobbyEntry`, `Matchmaker`)
로비 연결은 `Matchmaker.Join` 으로 방에 들어가고(복귀, 경기 다시 들어가기 포함), 방에서는 `Ready`(`Matchmaker.SetReady`)와 `Ping` 만 받는다(경기 명령에는 `NotReady`). 끊기면 `Matchmaker.Leave` 로 자리를 비운다.
대기방 규칙은 `Matchmaker` 의 요약 주석과 메서드 주석이 기준이다. 뼈대만 적는다.
- **들어가기**: 빠른 입장(들어갈 수 있는 가장 오래된 방, 없으면 새 방), 방 만들기, 방 입장(방 Id), 방 복귀(방 Id 와 방 토큰), 경기 다시 들어가기(그 계정의 진행 중인 경기. 그 방 자리의 방 상태에 이어 지금 좌석 토큰으로 `GameAssigned` 를 보내고 닫는다). 새 사람이 들어갈 수 있는지는 `Room.CanEnter` 하나로 정한다.
- **준비와 배정**: 새 사람이 들어오면 모두의 준비가 풀린다. 둘 다 준비하면 세션을 만들어 자리마다 `GameAssigned` 를 보내고 로비 연결을 닫는다. 방과 자리는 남는다.
- **서버 자리 대기열**: 세션 수가 다 차면 준비를 마친 방이 준비한 순서대로 `RoomRegistry.SessionQueue` 에서 기다리고, 순번을 방 상태로 받는다. 세션이 끝나면 맨 앞부터 배정한다.
- **경기 뒤**: 세션이 끝나면(입장 시간 초과로 취소된 것 포함) 방은 `ReturnTimeout` 동안 자리 주인이 방 토큰으로 돌아오기를 기다린다.
- **방 목록**(`/rooms`, HTTP GET): `Matchmaker.ListRooms` 의 답. 방마다 Id, 인원, 상태만 싣고 닉네임은 싣지 않는다(누구나 본다). 이 경로에 CORS 를 연다(`Program.cs`. 계정 API 는 따로 연다).
- **계정**: 참가하는 사람은 접속 토큰의 계정이다(`LobbyEntry` 가 찾는다). 계정의 닉네임과 PlayerId 가 자리에 남아 세션의 좌석으로 넘어간다(`PlayerProfile`). 방 복귀는 그 자리의 계정(같은 PlayerId)만 할 수 있고, 돌아올 때 계정의 지금 닉네임으로 바뀐다. 같은 계정이 여러 연결로 들어오는 것은 막지 않는다(한 방의 두 자리를 같은 계정이 차지할 수도 있다).

### 계정 HTTP API (`AccountEndpoints`)
경로는 Protocol 의 `ProtocolInfo`(`PasswordSignUpPath`, `PasswordLoginPath`, `GuestSignUpPath`, `GuestLoginPath`, `ProfilePath`, `NicknamePath`), 요청과 답은 Protocol 의 `Accounts` 타입이다. 세부 규칙은 `AccountEndpoints` 요약 주석이 기준이다.
- **아이디/비밀번호 계정 만들기**(POST): 아이디(`LoginIds`, 다듬어 소문자로)와 비밀번호(`Passwords`)를 검사하고 계정을 만들어 로그인까지 한다. 첫 닉네임은 아이디다. 쓰는 아이디면 `LoginIdTaken`. 주소별 속도 제한(`Server:SignUpsPerAddressPerHour`, 게스트 계정 만들기와 합쳐 센다)이 붙는다.
- **아이디/비밀번호로 로그인**(POST): 새 접속 토큰을 준다. 없는 아이디와 틀린 비밀번호는 같은 `WrongCredentials` 다. 주소별 속도 제한(`Server:PasswordLoginsPerAddressPerMinute`)이 붙는다.
- **게스트 계정 만들기**(POST): 닉네임을 검사하고(`Nicknames`) 계정을 만들어 로그인까지 한다. 답에 게스트 키와 접속 토큰이 함께 온다. 아이디/비밀번호 계정 만들기와 같은 속도 제한이 붙는다.
- **게스트 키로 로그인**(POST): 새 접속 토큰을 준다. 키에 맞는 계정이 없으면 `UnknownGuestKey`.
- **한 계정 한 곳**: 두 로그인은 그 계정의 앞 접속 토큰을 무효로 하고(DB 의 `revoked_at`. 만료될 때까지 남겨 "다른 곳에서 로그인"을 알아본다), 그 계정이 대기방에 붙어 있던 연결을 `LoggedInElsewhere` 로 닫는다(`Matchmaker.SignOut`). 경기 중이었으면 경기 연결도 같은 코드로 닫고 좌석 토큰을 새로 만들어(`GameHost.SignOut`), 답에 그 경기에 다시 들어갈 수 있는 남은 시간(`RejoinSecondsLeft`)을 싣는다. 같은 계정의 로그인이 동시에 오면 `AccountService` 가 계정 줄을 잠가 차례로 처리한다.
- **내 계정**(GET), **닉네임 바꾸기**(PUT): `Authorization: Bearer 접속 토큰` 으로 계정을 찾는다. 쓸 수 없는 토큰은 `LoginRequired`, 다른 곳의 로그인으로 무효가 된 토큰은 `LoggedInElsewhere` 다.
- **접속 토큰의 만료**: `Users:AccessTokenIdleTimeout` 동안 쓰지 않으면 만료된다. 토큰을 확인할 때(로비 참가, 내 계정, 닉네임 바꾸기) 남은 시간이 그 절반 아래면 만료를 지금부터 다시 그만큼 뒤로 미루고, 로그인한 때부터 `Users:AccessTokenMaxLifetime` 은 넘기지 않는다(`AccountService.CheckAccessTokenAsync`). 무효가 된 토큰은 미루지 않는다. 로그인 답의 `ExpiresInSeconds` 는 최대 수명이다. 클라이언트는 그때까지 토큰을 들고 있고, 그 전에 쓰지 않아 만료되면 `LoginRequired` 를 받아 다시 로그인한다. 경기 중 연결은 좌석 토큰을 쓰므로 만료와 상관없다.
- 실패는 HTTP 상태와 본문 `{ "Code": ... }`(Protocol 의 `AccountErrors`, 상태는 `AccountErrors.StatusOf`)다. 처리 중 예외는 본문 없는 500 이다.
- 모든 답은 캐시하지 않게 하고(no-store), 이 경로들에만 CORS 를 연다(웹 빌드).

### 인게임 (`GameEntry`, `GameHost`, `GameSession`)
인게임 연결은 `GameHost.Enter(세션 Id, 토큰)` 로 좌석에 앉고(맞지 않으면 `EntryDenied`), 메시지 루프(`SeatMessages`: `Ping`, 명령, `Resync`)를 돌다가 끊기면 좌석에서 나간다.
경기 진행 규칙은 `GameSession` 의 요약 주석과 메서드 주석이 기준이다. 뼈대만 적는다.
- **단계**: 입장 대기 → 경기 중(배치와 전투) → 끝. `EnterTimeout` 안에 두 좌석이 다 들어오지 않으면 `MatchCancelled` 로 취소한다. 끝나면 앉은 연결을 닫고 `GameHost` 목록에서 빠진다(`SessionEnded`).
- **명령**(`HandleAsync`): 요청 번호 확인 → `Guard(Apply)` → 바뀐 상태를 양쪽에 보냄 → 보낸 쪽에 결과. 상태가 결과보다 먼저 간다.
- **상태 갱신**: 경기 시작과 재입장에는 전체 스냅샷, 그 뒤에는 좌석마다 마지막으로 보낸 스냅샷과의 차이와 해시를 보낸다. 클라이언트가 적용한 결과가 어긋나 `Resync` 를 보내면 전체를 다시 보낸다.
- **시간 초과**: 턴이 다 되면 그 팀 대신 턴 종료, 배치가 다 되면 무작위 배치를 그 팀의 명령으로 낸다.
- **끊김과 재접속**: 끊기면 `ReconnectGrace` 동안 좌석을 비워 두고 상대에게 알린다. 같은 토큰으로 돌아오면 다시 앉고, 같은 토큰의 새 연결은 남아 있는 앞 연결을 넘겨받는다.
- **다른 곳에서 로그인**(`SignOut`): 좌석의 계정이 다른 곳에서 로그인하면 좌석 토큰을 새로 만들고(앞 기기의 토큰은 거절) 앉은 연결을 `LoggedInElsewhere` 로 닫은 뒤 끊김과 같이 처리한다. 새 로그인은 `GameHost.SeatOf` 의 토큰(로비의 `Rejoin` 이 건넨다)으로 들어와 지금 상태부터 이어서 한다.
- **무효 처리**: 코어 예외가 나면 승자 없이 끝내고 `MatchAborted` 를 보낸다(2장 4).

### 서버 종료 (`Program.cs` 의 `ApplicationStopping`)
Ctrl+C 등으로 서버를 끄면 연결이 끊기기 전에 아래를 차례로 한다(그러지 않으면 먼저 끊긴 쪽이 진다). 셋 다 새로 받기를 막고, 남은 연결에 `Maintenance` 를 보내고 닫는다.
1. `Matchmaker.Shutdown`: 방을 모두 없앤다.
2. `GameHost.Shutdown`: 남은 세션을 모두 끝낸다(`GameSession.Shutdown`). 경기 중이면 승자 없는 무효 처리(`GameEndReason.Aborted`) 뒤에 `Maintenance` 를 보내, 클라이언트가 서버 오류(`MatchAborted`)와 구분하게 한다. 재현 기록은 남기지 않는다.
3. `ConnectionRegistry.Shutdown`: 남은 연결(첫 메시지 전, 배정 뒤 입장 전 등)을 닫는다.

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
| `LoginRequired` | `LobbyEntry`(참가 메시지의 접속 토큰이 없거나 맞지 않거나 만료됨) | 닫음 |
| `LoggedInElsewhere` | `LobbyEntry`(다른 곳의 로그인으로 무효가 된 접속 토큰으로 참가. 방에 들어간 뒤 다시 확인할 때 포함), `Matchmaker.SignOut`(대기방에 있는 동안 같은 계정이 로그인), `GameSession.SignOut`(경기 중에 같은 계정이 로그인) | 닫음 |
| `RoomNotFound` | `Matchmaker`(방 입장: 없는 Id. 방 복귀: 없는 방, 맞지 않는 토큰, 비워진 자리. 경기 다시 들어가기: 진행 중인 경기 없음) | 닫음 |
| `RoomFull` | `Matchmaker`(방 입장: 자리가 찼거나 경기 중) | 닫음 |
| `EntryDenied` | `GameHost.Enter`, `GameSession.Enter`(없는 세션, 끝난 경기, 맞지 않는 토큰) | 닫음 |
| `MatchCancelled` | `GameSession`(`EnterTimeout` 안에 다 들어오지 않음) | 닫음 |
| `MatchAborted` | `GameSession`(코어 예외로 무효 처리. 종료 이벤트 뒤에 보낸다) | 닫음 |
| `InvalidMessage` | `LobbyEntry`, `SeatMessages`(해석할 수 없거나 지금 받을 수 없는 메시지) | 그대로 |

새 거절 사유는 맞는 코드를 골라 보낸다. 맞는 코드가 없으면 Core 에 추가하고(프로토콜 버전을 올린다) Unity 의 클라이언트에 문구를 넣는다.

### 사용자 DB (MySQL)
계정, 로그인 수단(아이디, 게스트 키의 해시), 비밀번호 해시, 접속 토큰의 해시를 둔다. 표의 모양은 `UsersDbContext` 요약 주석, 계정과 로그인 규칙은 `AccountService` 요약 주석이 기준이다.
- **비밀 설정 파일(`.env`)**: DB 접속 정보와 비밀번호 페퍼는 비밀이라 `appsettings.json` 과 저장소에 두지 않는다. 개발 PC 는 저장소 맨 위의 `.env` 에 둔다(`.env.example` 을 복사해 채운다. `.gitignore` 에 있어 git 에 올라가지 않는다).
  - 서버와 사용자 DB 테스트가 시작할 때 읽어 환경 변수로 넣는다(`EnvFile`, 형식은 그 요약 주석). 이름은 환경 변수 이름 그대로다(설정 키의 `:` 는 `__`).
  - 이미 있는 환경 변수가 이긴다. 운영은 저장소가 없어 `.env` 를 찾지 않으므로 같은 이름의 환경 변수로 넣는다. CI 도 환경 변수로 넣는다.
  - 값을 바꾸면 서버를 다시 켠다. `.env` 의 값은 화면이나 로그에 출력하지 않는다.
- **DB 접속**: 항목마다 한 줄인 `UsersDb__Server`, `UsersDb__Port`(없으면 MySQL 기본 포트), `UsersDb__Database`, `UsersDb__User`, `UsersDb__Password`(설정 키 `UsersDb:<항목>`). 서버가 이것으로 연결 문자열을 만든다(`UsersDatabase.ConnectionString`).
  - 그 밖의 MySQL 연결 옵션(MySqlConnector 의 연결 문자열 이름)도 `UsersDb__<옵션>` 한 줄로 더한다. 예: 관리형 DB 의 암호화 연결은 `UsersDb__SslMode=Required`.
  - 꼭 있어야 하는 항목이 빠졌거나 연결 옵션이 아닌 이름이 있으면 서버가 그 이름을 알리고 시작하지 않는다.
  - MySQL 쪽 비밀번호(`ALTER USER`)를 바꾸면 `UsersDb__Password` 도 같이 바꾼다.
- **비밀번호 페퍼**: `PasswordPeppers__<번호>`(설정 키 `PasswordPeppers:<번호>`) = 32바이트 이상 난수의 base64. DB 에도 두지 않는다. 값은 화면에 출력하지 않고 만들어 넣는다. 없거나 짧으면 서버가 시작하지 않는다.
  - 새 해시는 가장 큰 번호의 페퍼를 쓰고, 해시마다 쓴 번호가 DB 에 남는다. 페퍼를 바꿀 때는 새 번호를 더한다(옛 번호는 지우지 않는다). 옛 번호의 계정은 다음 로그인 때 새 번호로 다시 저장된다. 쓴 번호를 지우거나 값을 바꾸면 그 계정들은 로그인하지 못한다(로그인이 500 과 오류 로그로 드러난다).
  - 서버마다(개발 PC, 운영) 페퍼가 다르므로 DB 를 다른 서버로 옮기면 페퍼도 같이 옮긴다.
- **시작할 때**: `UsersMigration` 이 웹 서버가 열리기 전에 DB 를 최신 마이그레이션까지 올린다(DB 가 없으면 만든다). 접속 설정이 빠졌거나 연결하지 못하면 서버가 시작하지 않는다. `StartServer.bat` 은 서버를 켜기 전에 MySQL 의 Windows 서비스(파일 안의 `MYSQL_SERVICE`)가 도는지 보고, 꺼져 있으면 켠다(관리자 권한이 필요하다).
- **만료된 접속 토큰 지우기**: `AccessTokenCleanup` 이 서버가 시작할 때(마이그레이션 뒤) 한 번, 그 뒤 `Users:AccessTokenCleanupInterval` 마다 만료된 줄을 지운다(`expires_at` 색인으로 찾는다). 만료 전의 무효 토큰은 "다른 곳에서 로그인"을 알리려고 남긴다. 지우지 못하면(DB 끊김 등) 경고 로그만 남기고 다음 주기에 다시 한다.
- **새 개발 PC**: MySQL(8.0 이상)에 DB 와 전용 계정을 만들고(아래), 위 `.env` 를 채운다. 테스트는 실행마다 `minichess_test_` 로 시작하는 DB 를 만들고 지우므로 그 이름에도 권한을 준다.
  ```sql
  CREATE DATABASE IF NOT EXISTS minichess CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;
  CREATE USER IF NOT EXISTS 'minichess'@'localhost' IDENTIFIED BY '<비밀번호>';
  GRANT ALL PRIVILEGES ON `minichess`.* TO 'minichess'@'localhost';
  GRANT ALL PRIVILEGES ON `minichess\_test\_%`.* TO 'minichess'@'localhost';
  ```
- **테스트**: `MiniChess.Server.Users.Tests` 는 서버와 같은 접속 설정(`.env` 나 환경 변수)을 읽어 DB 이름만 바꿔 쓴다. 접속 설정이 없으면 무엇을 넣어야 하는지 알리며 실패한다(건너뛰지 않는다). 서버 테스트(`MiniChess.Server.Tests`)는 DB 를 쓰지 않는다(`ServerFactory` 가 `UsersMigration` 을 빼고, 계정과 토큰 정리는 메모리 가짜 `FakeAccounts` 를 부른다).

### 운영 설정 (`appsettings.json` 의 `MiniChess` 절)
서버 관리자가 바꾸는 값이다. 지금 값과 한 줄 설명은 `appsettings.json` 에 있다. 바꾼 뒤 서버를 다시 켠다. 명령줄(`--MiniChess:GameHost:MaxSessions=200`)이나 환경 변수(`MiniChess__GameHost__MaxSessions=200`)로도 덮어쓸 수 있다.
파일에 없는 항목은 설정 클래스의 기본값을 쓰고, 없는 이름(오타)이 있으면 서버가 시작하지 않고 오류를 낸다. 시간은 `"시:분:초"` 형식이다.

| 절:항목 | 뜻 | 코드 |
|---|---|---|
| `GameHost:MaxSessions` | 동시 세션 수(입장 대기 포함). 다 차면 준비를 마친 방은 서버 자리 대기열에서 기다린다 | `GameHostOptions` |
| `Lobby:ReturnTimeout` | 경기 뒤(취소 포함) 방으로 돌아와야 하는 시간 | `LobbyOptions` |
| `Lobby:RoomListLimit` | 방 목록에 싣는 방의 최대 수 | `LobbyOptions` |
| `GameSession:EnterTimeout` | 배정 뒤 두 사람이 인게임 연결로 다 들어와야 하는 시간 | `GameSessionOptions` |
| `GameSession:ReconnectGrace` | 경기 중 끊긴 좌석이 돌아올 수 있는 시간. 0 이면 끊기는 즉시 끝낸다 | `GameSessionOptions` |
| `Server:SendTimeout` | 보내기 하나의 제한 시간 | `ServerOptions` |
| `Server:HandshakeTimeout` | 접속 뒤 첫 메시지(참가, 입장)의 제한 시간 | `ServerOptions` |
| `Server:MaxConnections` | 전체 연결 수 상한(로비와 인게임 연결 모두) | `ServerOptions` |
| `Server:MaxConnectionsPerAddress` | 주소(IP)별 연결 수 상한 | `ServerOptions` |
| `Server:TrustedProxies` | 믿을 리버스 프록시(위 "리버스 프록시 뒤에 배포할 때"). 형식이 틀리면 서버가 시작하지 않는다 | `ServerOptions` |
| `Server:SignUpsPerAddressPerHour` | 한 주소(IP)에서 한 시간에 만들 수 있는 계정 수(아이디/비밀번호와 게스트를 합쳐 센다). 1 보다 작으면 서버가 시작하지 않는다. 같은 공유기, PC방, 통신사 NAT 뒤의 여러 명이 한 주소로 보이므로 출시 전에 실제 사용에 맞게 다시 정한다 | `ServerOptions` |
| `Server:PasswordLoginsPerAddressPerMinute` | 한 주소(IP)에서 1분에 할 수 있는 아이디/비밀번호 로그인 수(성공 포함. 비밀번호 대입 방지). 1 보다 작으면 서버가 시작하지 않는다. 같은 주소 뒤의 여러 명도 함께 세므로 출시 전에 다시 정한다 | `ServerOptions` |
| `Users:AccessTokenIdleTimeout` | 접속 토큰을 이만큼 쓰지 않으면 만료된다. 쓰는 동안은 만료가 지금부터 이만큼 뒤로 미뤄진다. 0 이하면 서버가 시작하지 않는다 | `UsersOptions` |
| `Users:AccessTokenMaxLifetime` | 접속 토큰을 계속 써도 로그인한 때부터 이만큼 지나면 만료된다(로그인 답의 `ExpiresInSeconds`). `AccessTokenIdleTimeout` 보다 짧으면 서버가 시작하지 않는다 | `UsersOptions` |
| `Users:AccessTokenCleanupInterval` | 만료된 접속 토큰을 DB 에서 지우는 주기(서버가 시작할 때도 한 번 지운다). 0 이하면 서버가 시작하지 않는다 | `UsersOptions` |
| `Log:Folder` | 로그 파일 폴더(하루 한 파일). 비우면 파일 로그를 쓰지 않는다 | `LogOptions` |
| `Log:RetainedFiles` | 남겨 둘 로그 파일 수 | `LogOptions` |

**운영 확인**: 서버가 도는 PC 에서 `http://localhost:5055/status` 를 열면 지금 연결 수, 대기방 수(경기 중인 방 포함), 도는 경기 수를 JSON 으로 보여 준다(`{"connections":2,"rooms":1,"sessions":0}`). 다른 PC 에서 열거나 프록시를 거쳐 오면(`X-Forwarded-For` 의 주소가 다른 PC) 404 다.

### 클라이언트와 맞아야 하는 값
운영 설정에 두지 않는다. Protocol 에 있고, 서버의 설정 클래스는 그 값을 기본값으로 쓴다(테스트에서만 바꾼다).

| 값 | 뜻 | 서버에서 쓰는 곳 |
|---|---|---|
| `ProtocolInfo.PingIntervalSeconds` | 클라이언트가 Ping 을 보내는 간격 | |
| `ProtocolInfo.ConnectionTimeoutSeconds` | 이 시간 동안 아무것도 받지 못하면 끊긴 것으로 본다(양쪽 모두) | `ServerOptions.ConnectionTimeout` |
| `ProtocolInfo.MaxMessageBytes` | 메시지 하나의 최대 크기. 넘으면 끊는다 | `PlayerConnection` |
| `OnlineMatch.TurnTimeSeconds`, `SetupTimeSeconds` | 턴, 배치 제한 시간 | `GameSessionOptions.TurnTime`, `SetupTime` |

## 5. 로그와 재현

- 로그는 콘솔과 파일(`Log:Folder`)에 같은 수준으로 남는다. 파일은 백그라운드로 써서 잠금 안의 로그가 디스크를 기다리지 않는다(밀린 로그가 넘치면 버린다). 콘솔(특히 Windows)은 느리므로 운영에서 부하가 크면 `Logging:Console:LogLevel:Default` 를 `Warning` 으로 올리고 파일을 본다.
- 한 줄 로그에 연결, 방(만들기, 들어가기, 나가기, 복귀), 경기 배정, 세션(생성, 입장, 명령 결과, 시간 초과, 종료), 만료된 접속 토큰 정리(지운 줄이 있을 때 그 수. 지우지 못하면 경고), 서버 종료가 남는다. 세션 수가 다 차 세션을 만들지 못할 때(`Session refused`, `... no session is free`)와 연결을 거절할 때(`rejected: {코드} ({이유})`)는 경고다.
- 메시지 본문까지 보려면 `appsettings` 의 `Logging:LogLevel` 에 `"MiniChess.Server.Connections": "Debug"` 를 넣는다(좌석 토큰, 방 토큰, 접속 토큰 값은 가려진다). 참가, 방, 세션 생성과 입장 줄과 계정 API 의 줄(계정 만들기, 로그인, 닉네임 바꾸기)에는 플레이어가 `닉네임#PlayerId` 로 남는다(둘 다 공개 값). 비밀번호 로그인 실패는 주소만 남긴다. 비밀번호, 게스트 키, 접속 토큰은 어디에도 남기지 않는다.
- 무효 처리하면 오류 로그에 `seed=... replay={...}` 가 남는다. `replay` 값을 `MatchRecord.Replay(json, GameSessionOptions.CreateGame)`(기본 `OnlineMatch.Create`)에 넣으면 같은 경기를 같은 순서로 다시 진행해 같은 예외를 낸다. 테스트로 옮겨 원인을 찾는다(`GameSessionTests.CoreException_AbortsTheMatch_AndLogsAReplayThatReproducesIt` 참고).

## 6. 테스트 지도

`tests/MiniChess.Server.Game.Tests/`: 인게임 단위 테스트. 가짜 연결(`Support/FakeClient`)과 가짜 시계(`FakeTimeProvider`)로 소켓과 실제 대기 없이 돈다. `Support/TestSession` 이 가짜 시계의 `GameHost` 와 세션 하나, 두 가짜 연결을 만든다.

| 파일 | 보는 것 |
|---|---|
| `GameSessionTests` | 세션 하나: 토큰 입장, 시간 초과, 끊김과 재접속, 다른 곳에서 로그인(좌석 토큰 바꾸기, 앞 연결 닫기, 남은 시간), 상태 갱신의 차이와 재동기화, 코어 예외와 재현 기록. 가짜 연결은 받은 차이를 클라이언트처럼 적용해 해시로 확인한다 |
| `GameHostTests` | 세션 수 제한, 서버 종료, 여러 세션이 동시에 도는 경우 |
| `MatchRecordTests` | 재현 기록을 다시 진행하면 같은 경기가 되는지 |
| `SessionTokenTests` | 좌석 토큰(짐작할 수 없음, 자기 값만 맞음, 로그에 값이 드러나지 않음) |

`tests/MiniChess.Server.Users.Tests/`: 사용자 계층 테스트. 실제 MySQL 에 돈다(4장 "사용자 DB"). `Support/TestDatabase` 가 실행마다 새 DB 를 만들어 마이그레이션을 적용하고(마이그레이션도 같이 시험한다) 끝나면 지운다. 시간은 `FakeTimeProvider` 로 넘긴다.

| 파일 | 보는 것 |
|---|---|
| `PasswordHasherTests` | 비밀번호 해시(DB 없음): 해시마다 새 솔트, 페퍼가 다르면 맞지 않음, 저장한 페퍼 번호와 반복 횟수로 확인, 다시 해시할 조건, 페퍼 검사 |
| `AccountServiceTests` | 아이디/비밀번호 계정 만들기(해시만 저장, 쓰는 아이디, 동시에 같은 아이디), 비밀번호 로그인(틀린 비밀번호, 페퍼, 페퍼를 바꾼 뒤 다시 해시), 게스트 계정 만들기, 게스트 키로 로그인, 접속 토큰으로 찾기, 유휴 만료와 쓰면 만료 미루기(최대 수명까지, 무효 토큰은 미루지 않음), 토큰 시간 설정 검사, 로그인하면 앞 토큰이 무효(다른 곳에서 로그인, 동시 로그인), 만료된 토큰 지우기(만료 전의 무효 토큰은 남김), 닉네임 규칙과 바꾸기, 비밀 값은 해시로만 저장 |
| `MigrationTests` | 모델을 바꾸고 마이그레이션을 만들지 않았는지(DB 없이 돈다) |
| `UsersDatabaseTests` | DB 접속 설정(`UsersDb` 절)으로 연결 문자열 만들기: 항목과 그 밖의 연결 옵션, 빠진 항목, 틀린 이름의 값을 드러내지 않음(DB 없이 돈다) |

`tests/MiniChess.Server.Tests/`: 서버 프로젝트의 테스트.

| 파일 | 방식 | 보는 것 |
|---|---|---|
| `MatchmakerTests` | 가짜 연결, 가짜 시계 | 대기방 규칙 전부: 입장, 준비와 배정, 준비 풀림, 복귀(그 자리의 계정만, 지금 닉네임으로)와 복귀 시간, 서버 자리 대기열, 퇴장, 다른 곳에서 로그인한 계정 내보내기, 경기 다시 들어가기, 방 목록, 서버 종료 |
| `ConnectionRegistryTests` | 가짜 연결 | 연결 수 제한(전체, 주소별), 서버 종료 때 남은 연결 정리 |
| `PlayerConnectionTests` | 가짜 소켓 | 보내기 큐, 거절에 쓰는 코드, Debug 로그의 비밀 값 가림 |
| `AccessTokenCleanupTests` | 가짜 계정, 가짜 시계 | 만료된 접속 토큰 정리: 시작할 때 한 번, 그 뒤 주기마다, 실패해도 다음 주기에 다시, 0 주기는 거절 |
| `EnvFileTests` | 임시 파일 | 비밀 설정 파일(`.env`) 읽기: 줄 형식, 따옴표와 특수 문자, 이미 있는 환경 변수, 형식 오류에 줄 내용을 드러내지 않음 |
| `CommentRuleTests` | 소스 파일 읽기 | 주석 규칙(9장) 중 기계적으로 찾을 수 있는 것 |
| `ClientEntryTests` | WebSocket | 연결 수 제한, 첫 메시지 제한 시간, 프록시가 보낸 클라이언트 주소, `/status`, `/rooms` 와 CORS |
| `LobbyTests` | WebSocket | 참가 검사(로그인, 다른 곳의 로그인으로 무효가 된 토큰 포함), 접속 토큰의 계정으로 입장, 대기방 입장과 준비, 경기 배정, 가득 찬 서버 |
| `AccountEndpointsTests` | HTTP, 가짜 계정 | 계정 API: 아이디/비밀번호와 게스트의 계정 만들기와 로그인, 내 계정, 닉네임 바꾸기, 다시 로그인하면 앞 로그인이 대기방에서 나가고 그 토큰이 거절됨, 경기 중에 다시 로그인하면 경기가 새 로그인으로 넘어감(남은 시간, `Rejoin`), 실패 코드와 HTTP 상태, 주소별 속도 제한(계정 만들기, 비밀번호 로그인), 페퍼가 없으면 시작하지 않음, CORS, 캐시 금지 |
| `GameEntryTests` | WebSocket | 토큰으로 인게임 입장 |
| `MatchFlowTests` | WebSocket | 대기방 → 인게임 → 복귀와 다음 경기, 요청 번호, 숨김 규칙, 잘못된 입력, 무응답, 끊김과 재접속, 서버 종료 |

- WebSocket 테스트는 `Support/ServerFactory`(테스트 서버)와 `Support/TestClient`(받은 차이를 적용해 상태를 채워 두는 클라이언트)를 쓴다. 공용 단계는 `Support/MatchSteps` 에 있다.
- 테스트 서버의 계정은 메모리 가짜(`Support/FakeAccounts.Shared`)다. `MatchSteps.Join()` 은 참가마다 새 계정의 접속 토큰을 내고, `MatchSteps.Return(방 상태)` 는 그 자리의 계정으로 다시 로그인한 토큰을 낸다. 그래서 서버 테스트는 MySQL 없이 돈다.
- 두 사람을 한 방에 넣을 때는 한쪽이 방을 만들고 다른 쪽이 그 Id 로 들어온다(`MatchSteps.EnterOneRoomAsync`. 앞 테스트가 남긴 방과 섞이지 않게).
- 설정을 바꾼 서버는 `ServerFactory.With(...)` 로 만든다. 테스트 서버는 보낸 쪽 주소가 없으므로, 주소가 필요한 테스트는 `With(remoteAddress:)` 로 정한다.
- 테스트 서버는 경고 이상만 로그에 남기고 파일 로그는 쓰지 않는다. 거절 테스트의 경고 몇 줄은 정상이다.

## 7. 작업별 체크리스트

### Core 갱신
1. Core 저장소에서 고치고 push 한다(이 저장소의 `Core/` 에서 고치지 않는다).
2. 이 저장소와 Unity 저장소의 서브모듈 포인터를 같은 Core 커밋으로 올린다. 버전이나 설정 지문이 다르면 클라이언트가 참가하지 못한다.
3. `dotnet test MiniChess.Server.sln` 으로 확인한다. 포인터 커밋 메시지는 `chore(Core): Core 를 <그 Core 커밋 요약> 커밋으로 갱신`.

### 대기방 규칙 추가와 변경
- `Matchmaker` 잠금 안에서 바꾸고, 자리와 연결과 세션은 `RoomRegistry` 를 거친다(2장 9). 바꾼 뒤 방 상태를 보낸다(`SendState`. 대기열 순번이 바뀌면 `SendQueueStates`).
- 새 사람이 들어갈 수 있는지는 `Room.CanEnter` 한 곳에 둔다(빠른 입장, 방 입장, 방 목록이 같이 쓴다).
- 거절은 4장 "실패와 오류" 의 코드에서 고른다.
- `MatchmakerTests` 에 단위 테스트를 넣는다(시간은 `FakeTimeProvider.Advance`). WebSocket 흐름이 바뀌면 `LobbyTests` 나 `MatchFlowTests` 도 본다.

### 세션의 처리 추가와 변경
- 경기를 바꾸는 새 처리는 잠금 안에서 `Guard` 로 감싸고, 코어 호출은 `Apply`(재현 기록)로 한다. 시점 메시지는 `SendViews` 로 보낸다. 끝났을 수 있는 처리 뒤에는 `EndIfOver` 를 부른다.
- 새 시간 제한은 `TimeProvider` 타이머로 만들고 `Fire` 로 처리를 시작한다(예외가 로그에 남는다). 늦게 도착한 타이머가 지난 일을 하지 않게 턴 번호나 차례로 확인한다.
- `GameSessionTests` 에 단위 테스트를 넣는다. 시간은 `FakeTimeProvider.Advance` 로 넘긴다.
- 클라이언트가 받는 메시지나 그 순서를 바꾸면 Unity 저장소의 `OnlineMatchClient` 도 같이 본다(특히 연결이 닫히는 순간: 클라이언트는 닫히기 전에 받은 상태와 오류로 안내를 정한다). WebSocket 흐름은 `MatchFlowTests` 에서 확인한다.

### 계정 API 추가와 변경
- 경로, 요청과 답의 형식, 실패 코드는 Core 의 Protocol(`ProtocolInfo`, `Accounts`)에 둔다. 바꾸면 Core 를 먼저 고친다(위 "Core 갱신", 프로토콜 버전을 올린다).
- 끝점은 `AccountEndpoints`, 계정 일은 `IAccounts`(구현 `AccountService`)에 둔다. 다른 로그인 수단(소셜)은 수단마다 경로를 따로 두고 같은 계정에 로그인 수단(`AuthIdentity`)을 더하는 메서드로 붙인다(아이디/비밀번호가 그 예다). DB 를 부르는 일은 서버의 잠금 안에서 하지 않는다.
- `AccountEndpointsTests`(가짜 계정)와 `AccountServiceTests`(실제 DB)에 테스트를 넣고, `Support/FakeAccounts` 가 같은 동작을 흉내 내게 고친다.

### DB 스키마 변경
1. `MiniChess.Server.Users` 의 표 타입과 `UsersDbContext.OnModelCreating` 을 고친다. 표와 열 이름은 소문자와 밑줄(열 이름은 `OnModelCreating` 이 자동으로 바꾼다), 정확히 비교할 값은 `ascii_bin` 으로 둔다.
2. 저장소 루트에서 `dotnet tool restore` 뒤 `dotnet ef migrations add <바꾼 내용 이름> --project src/MiniChess.Server.Users --output-dir Migrations` 로 마이그레이션을 만들고, 만들어진 `Up`/`Down` 을 읽어 본다. 이미 커밋한 마이그레이션은 고치지 않고 새 마이그레이션을 더한다.
3. `MiniChess.Server.Users.Tests` 를 돌린다(`MigrationTests` 가 빠진 마이그레이션을, `TestDatabase` 가 적용 실패를 잡는다). 서버는 다음에 켤 때 마이그레이션을 적용한다.
- EF Core 버전은 `MiniChess.Server.Users.csproj` 의 `Microsoft.EntityFrameworkCore.Relational`, `Design` 과 `.config/dotnet-tools.json` 의 `dotnet-ef` 를 같은 버전으로 올린다.

### 운영 설정 추가
1. 그 값을 쓰는 설정 클래스(`GameHostOptions`, `GameSessionOptions`, `LobbyOptions`, `ServerOptions`, `LogOptions`, `UsersOptions`)에 속성과 기본값을 넣는다. 새 클래스면 `Program.cs` 에서 `Settings<T>(services, "절 이름")` 으로 등록한다.
2. `appsettings.json` 의 `MiniChess` 절에 같은 이름으로 넣고 한 줄 설명을 단다. 기본값과 같은 값으로 둔다.
3. 4장 "운영 설정" 표에 넣는다. 클라이언트와 맞아야 하는 값(프로토콜, 규칙)은 운영 설정에 두지 않는다.

## 8. 이 문서를 고쳐야 할 때

- 폴더를 추가, 삭제, 이름 변경했거나 폴더의 책임이나 먼저 볼 타입이 바뀌었을 때(1장)
- 2장의 규칙, 3장의 잠금(잠금 추가, 순서)이 바뀌었을 때
- 흐름의 뼈대, 서버 종료 처리, 실패와 오류를 보내는 곳, 운영 설정 항목, 사용자 DB 의 연결과 준비 방법, 클라이언트와 맞아야 하는 값의 위치가 바뀌었을 때(4장)
- 로그 형식이나 재현 방법이 바뀌었을 때(5장)
- 테스트 파일을 추가, 삭제, 이름 변경했을 때(6장)

대기방과 세션의 세부 규칙은 타입 요약 주석에 적고 여기에는 뼈대만 둔다. 이 문서에는 개수, 설정 값, 버전 번호, 줄 번호처럼 자주 바뀌는 값을 적지 않는다(설정 값은 `appsettings.json` 에 있다).

## 9. 주석 규칙

- 주석에는 코드가 지금 무엇을, 왜 하는지만 적는다. 예전 동작과 바뀐 이력은 커밋 메시지에, 기획 결정과 확정 여부는 `Core/GAME_DESIGN.md` 에 둔다.
- 규칙의 자세한 설명은 그 일을 하는 타입의 요약 주석 한 곳에 둔다(끝점과 설정 연결은 `Program.cs`). 이 문서와 호출하는 쪽은 그 타입을 가리킨다.
- 값을 다시 적지 않는다. 설정 값은 설정 클래스와 `appsettings.json`, 프로토콜 버전은 `ProtocolInfo.Version`, 숨김 대상 같은 게임 규칙은 Core 에 있다. 잰 시간이나 크기도 적지 않는다.
- 코드 주석에서 이 문서를 가리킬 때는 장 번호가 아니라 절 이름을 쓴다(예: README "운영 설정"). 장 번호는 문서를 고치면 바뀐다.
- 동작을 바꾸면 그 동작을 설명하는 주석도 같이 고친다. 다른 파일(요약 주석, 호출하는 쪽, 테스트 설명, 이 문서)에 있는 설명도 찾아서 고친다.
- 출처와 확정 표기, 프로토콜 버전 번호, 잰 값(ms, KB, MB), README 장 번호는 `CommentRuleTests` 가 검사한다. 나머지 규칙은 검사하지 않는다.
- `Migrations/` 는 도구가 만든 파일이라 주석을 고치지 않는다(`CommentRuleTests` 는 검사한다).
