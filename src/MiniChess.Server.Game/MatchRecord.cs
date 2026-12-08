using System.Text.Json.Nodes;
using MiniChess.Core.Common;
using MiniChess.Core.Controller;
using MiniChess.Protocol;

namespace MiniChess.Server.Game;

/// <summary>
/// 경기 재현 기록: 경기 시드와, 경기 상태를 바꾼 일(명령, 연결 끊김)을 순서대로 모은다.
/// 서버가 시간 초과로 그 팀 대신 낸 턴 종료와 무작위 배치도 명령으로 들어간다.
/// 코어는 같은 시드와 같은 명령 순서면 같은 결과를 내므로, 같은 설정의 경기를 이 시드로 만들어 기록을 차례로 실행하면(Replay) 같은 경기가 된다.
/// 서버(GameSession)와 Replay 는 기록 한 건을 같은 경로(Run)로 실행한다.
/// 서버 오류로 경기를 무효 처리할 때 로그에 한 줄(ToJson)로 남겨, 그 오류를 테스트나 개발 PC 에서 그대로 다시 일으킨다.
/// 실패한 명령은 상태를 바꾸지 않으므로 넣지 않는다(예외를 낸 명령은 넣는다). 그래서 기록 길이는 경기 길이를 넘지 않는다.
/// </summary>
public sealed class MatchRecord
{
    private readonly List<(Team Team, string? Message)> _entries = new();

    public MatchRecord(long seed)
    {
        Seed = seed;
    }

    public long Seed { get; }

    public int Count => _entries.Count;

    /// <summary>
    /// 기록 한 건을 경기에 실행한다: 명령, 또는 command 가 null 이면 연결 끊김(GameController.EndByDisconnect).
    /// 끊김은 이미 끝난 경기면 아무것도 하지 않는 성공이다.
    /// </summary>
    public static CommandOutcome Run(GameController game, Team team, CommandMessage? command)
    {
        return command == null ? CommandOutcome.Ok(game.EndByDisconnect(team)) : CommandExecutor.Execute(game, team, command);
    }

    /// <summary>명령, 또는 command 가 null 이면 연결 끊김. 명령은 넣는 순간의 내용으로 적어 둔다.</summary>
    public void Add(Team team, CommandMessage? command)
    {
        _entries.Add((team, command == null ? null : ProtocolJson.Encode(command)));
    }

    /// <summary>{"Seed":..., "Entries":[{"Team":"Player1","Message":{명령 메시지}}, {"Team":"Player2","Disconnect":true}]}</summary>
    public string ToJson()
    {
        var entries = new JsonArray();
        foreach ((Team team, string? message) in _entries)
        {
            var entry = new JsonObject { ["Team"] = team.ToString() };
            if (message == null)
                entry["Disconnect"] = true;
            else
                entry["Message"] = JsonNode.Parse(message);
            entries.Add(entry);
        }

        return new JsonObject { ["Seed"] = Seed, ["Entries"] = entries }.ToJsonString();
    }

    /// <summary>
    /// 기록(ToJson)대로 경기를 다시 진행한다. createGame 은 서버와 같은 설정으로 시드의 경기를 만든다(기본 GameSessionOptions.CreateGame).
    /// 서버와 같은 경로(Run)로 실행하므로, 서버에서 예외를 낸 명령은 여기서도 같은 예외를 낸다.
    /// </summary>
    public static GameController Replay(string json, Func<long, GameController> createGame)
    {
        JsonNode root = JsonNode.Parse(json) ?? throw new ArgumentException("빈 기록", nameof(json));
        GameController game = createGame(root["Seed"]!.GetValue<long>());

        foreach (JsonNode? entry in root["Entries"]!.AsArray())
        {
            Team team = Enum.Parse<Team>(entry!["Team"]!.GetValue<string>());
            CommandMessage? command = entry["Disconnect"] != null
                ? null
                : (CommandMessage)ProtocolJson.DecodeClient(entry["Message"]!.ToJsonString())!;
            Run(game, team, command);
        }

        return game;
    }
}
