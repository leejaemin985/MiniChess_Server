namespace MiniChess.Server.Game;

/// <summary>거절: 클라이언트에 보낼 연결 오류 코드(Protocol 의 ConnectionErrors)와, 로그에만 남길 설명.</summary>
public sealed record Refusal(string Code, string Detail);
