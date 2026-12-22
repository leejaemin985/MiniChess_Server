# MiniChess Server

미니체스 온라인 대전 서버(ASP.NET Core net8.0, WebSocket). 경기 규칙과 메시지 형식은 `Core/` 서브모듈(`MiniChess_Core`)을 쓴다.
클라이언트는 Unity 저장소 `../MiniChess_unity` 이고, 같은 Core 를 `Assets/Scripts/Core` 서브모듈로 쓴다.
상위 폴더에 다른 프로젝트의 CLAUDE.md 가 있으면, 그 프로젝트의 구조, 네임스페이스, 도구 설명은 이 저장소와 상관없다.

## 먼저 읽을 것

- `README.md`: 이 저장소의 지도(계층과 폴더, 처음 읽는 순서, 헷갈리는 이름, 깨면 안 되는 규칙, 잠금, 흐름, 테스트 지도, 작업별 체크리스트, 주석 규칙).
- 규칙 엔진과 프로토콜은 `Core/README.md`, 게임 규칙과 기획 결정은 `Core/GAME_DESIGN.md`.

## 확인 명령

- `dotnet test MiniChess.Server.sln`. push 하면 CI 가 빌드(경고도 실패)와 테스트를 돌린다.
- 서버 실행과 사용자 DB 테스트(`MiniChess.Server.Users.Tests`)에는 MySQL 과 접속 설정(저장소 맨 위 `.env` 의 `UsersDb__*`)이 필요하고, 서버 실행에는 비밀번호 페퍼(`.env` 의 `PasswordPeppers__1`)도 필요하다(README "사용자 DB"). `.env` 를 통째로 읽거나 출력하지 않고, DB 비밀번호와 페퍼 값은 출력하지 않는다.
- 사용자가 `StartServer.bat`(포트 5055)으로 서버를 켜 두면 `src/MiniChess.Server/bin` 이 잠긴다(MSB3027). 그 서버는 요청 없이 끄지 않는다. 테스트 프로젝트마다 `-o artifacts/<이름>`(git 제외 폴더)으로 빌드하고 그 dll 을 `dotnet test` 로 돌린다. 저장소 밖에 빌드하면 `.env` 를 찾지 못한다.

## 작업 규칙

- `Core/` 는 이 저장소에서 고치지 않는다. Core 저장소에서 고쳐 push 한 뒤, 이 저장소와 Unity 저장소의 서브모듈 포인터를 같은 커밋으로 올린다.
- 좌석 토큰, 방 토큰, 비밀번호, 페퍼, 게스트 키, 접속 토큰 값은 로그에 남기지 않고 다른 사람에게 보내지 않는다(README "깨면 안 되는 규칙").
- DB 스키마를 바꾸면 마이그레이션을 만든다(README "DB 스키마 변경"). 이미 커밋한 마이그레이션은 고치지 않는다.
- 코드를 바꾸면 README 의 "이 문서를 고쳐야 할 때" 와 "주석 규칙" 에 해당하는지 확인한다.
- 3개 이상 파일을 고치는 작업은 계획(대상 파일, 변경 내용, 영향 범위)을 먼저 보이고 확인을 받는다. 기능 개발과 버그 수정은 근본적 방법, 실용적 방법, 추천을 함께 제시한다. 애매하면 묻는다.
- 커밋은 요청할 때만 하고, 논리적 단위로 나눈다.

## 커밋 메시지

`{type}({scope}): {한국어 설명}`. type 은 feat, fix, refactor, style, docs, test, chore, perf, ci.

```
feat(Server): 경기 수가 다 차면 준비를 마친 순서대로 서버 자리를 기다리는 대기열 추가
chore(Core): Core 를 서버 자리 대기 순번 커밋으로 갱신 (프로토콜 23)
```
