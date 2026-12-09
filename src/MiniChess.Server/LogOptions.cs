namespace MiniChess.Server;

/// <summary>파일 로그 설정. appsettings.json 의 "MiniChess:Log" 절에서 바꾼다. 어느 수준까지 남길지는 콘솔과 같은 Logging:LogLevel 이 정한다.</summary>
public sealed class LogOptions
{
    /// <summary>로그 파일을 쓸 폴더(서버를 켠 폴더 기준). 하루에 한 파일(server-날짜.log)이다. 비우면 파일 로그를 쓰지 않는다.</summary>
    public string Folder { get; set; } = "logs";

    /// <summary>남겨 둘 로그 파일 수. 넘으면 오래된 파일부터 지운다.</summary>
    public int RetainedFiles { get; set; } = 14;
}
