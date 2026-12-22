namespace MiniChess.Server;

/// <summary>
/// 개발 PC 의 비밀 설정 파일(저장소 맨 위, MiniChess.Server.sln 옆의 .env)을 읽어 환경 변수로 넣는다. DB 접속 정보와 비밀번호 페퍼를 둔다(README "사용자 DB").
/// 서버(Program.cs)가 설정을 읽기 전에 부르고, 사용자 DB 테스트도 이 파일을 같이 컴파일해 같은 값을 읽는다.
///   - 줄마다 이름=값. 이름은 환경 변수 이름 그대로 쓴다(설정 키의 ":" 는 "__"). 빈 줄과 # 로 시작하는 줄은 건너뛴다.
///   - 값은 첫 = 뒤 전부다. 앞뒤 공백과 값을 감싼 따옴표 한 쌍만 벗기고, $ 나 \ 는 그대로 둔다(비밀번호가 바뀌지 않게). 빈 값은 없는 것으로 본다.
///   - 이미 있는 환경 변수는 덮지 않는다. 그래서 운영(저장소가 없어 .env 를 찾지 않는다)과 CI 는 환경 변수만 쓴다.
///   - 형식이 틀린 줄이 있으면 줄 번호만 알리고 멈춘다(줄 내용은 비밀일 수 있어 알리지 않는다).
/// </summary>
public static class EnvFile
{
    public const string FileName = ".env";

    /// <summary>저장소 맨 위를 알아보는 파일.</summary>
    private const string RepositoryMarker = "MiniChess.Server.sln";

    /// <summary>저장소 맨 위의 .env 를 찾아 넣는다. 읽은 파일의 경로를 돌려주고, 찾지 못하면 아무것도 하지 않고 null 을 돌려준다.</summary>
    public static string? Load()
    {
        string? path = Find();
        if (path != null)
            Load(path);
        return path;
    }

    /// <summary>파일 하나를 읽어 넣는다.</summary>
    public static void Load(string path)
    {
        string[] lines = File.ReadAllLines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            int equals = line.IndexOf('=');
            string name = equals > 0 ? line[..equals].Trim() : "";
            if (name.Length == 0 || name.Any(char.IsWhiteSpace))
                throw new FormatException($"{path} 의 {i + 1}번째 줄이 \"이름=값\" 형식이 아니다");

            string value = Unquote(line[(equals + 1)..].Trim());
            if (value.Length > 0 && Environment.GetEnvironmentVariable(name) == null)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0] ? value[1..^1] : value;

    // 실행 파일 폴더와 지금 폴더에서 위로 올라가며 저장소 맨 위를 찾는다(테스트를 저장소 밖 폴더에 빌드해도 지금 폴더로 찾는다).
    private static string? Find()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (DirectoryInfo? folder = new(start); folder != null; folder = folder.Parent)
            {
                if (!File.Exists(Path.Combine(folder.FullName, RepositoryMarker)))
                    continue;

                string path = Path.Combine(folder.FullName, FileName);
                return File.Exists(path) ? path : null;
            }
        }

        return null;
    }
}
