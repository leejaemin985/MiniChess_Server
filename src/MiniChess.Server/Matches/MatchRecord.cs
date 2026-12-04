using System.Text.Json.Nodes;
using MiniChess.Core.Common;
using MiniChess.Core.Controller;
using MiniChess.Protocol;

namespace MiniChess.Server.Matches;

/// <summary>
/// 경기 재현 기록: 경기 시드와, 경기 상태를 바꾼 일(성공한 명령, 시간 초과로 끝낸 턴, 무작위 배치, 연결 끊김)을 순서대로 모은다.
/// 코어는 같은 시드와 같은 명령 순서면 같은 결과를 내므로, 같은 설정의 경기를 이 시드로 만들어 기록을 차례로 실행하면(Replay) 같은 경기가 된다.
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

    /// <summary>명령 메시지. 넣는 순간의 내용으로 적어 둔다.</summary>
    public void Add(Team team, CommandMessage command)
    {
        _entries.Add((team, ProtocolJson.Encode(command)));
    }

    /// <summary>서버가 대신 낸 배치(배치 시간 초과의 무작위 배치). 같은 내용의 배치 명령으로 적는다.</summary>
    public void Add(PlaceUnitsRequest request, int turnNumber)
    {
        Add(request.Team, new PlaceUnitsMessage
        {
            TurnNumber = turnNumber,
            Placements = request.Placements
                .Select(placement => new PlacementEntry { CharacterId = placement.CharacterId, Position = placement.Position })
                .ToList(),
        });
    }

    /// <summary>연결 끊김으로 경기를 끝냈다(GameController.EndByDisconnect).</summary>
    public void AddDisconnect(Team team)
    {
        _entries.Add((team, null));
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
    /// 기록(ToJson)대로 경기를 다시 진행한다. createGame 은 서버와 같은 설정으로 시드의 경기를 만든다(기본 MatchOptions.CreateGame).
    /// 기록의 명령은 서버에서처럼 CommandExecutor 로 실행하므로, 서버에서 예외를 낸 명령은 여기서도 같은 예외를 낸다.
    /// </summary>
    public static GameController Replay(string json, Func<long, GameController> createGame)
    {
        JsonNode root = JsonNode.Parse(json) ?? throw new ArgumentException("빈 기록", nameof(json));
        GameController game = createGame(root["Seed"]!.GetValue<long>());

        foreach (JsonNode? entry in root["Entries"]!.AsArray())
        {
            Team team = Enum.Parse<Team>(entry!["Team"]!.GetValue<string>());
            if (entry["Disconnect"] != null)
            {
                game.EndByDisconnect(team);
                continue;
            }

            var command = (CommandMessage)ProtocolJson.DecodeClient(entry["Message"]!.ToJsonString())!;
            CommandExecutor.Execute(game, team, command);
        }

        return game;
    }
}
