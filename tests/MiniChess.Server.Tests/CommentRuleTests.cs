using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace MiniChess.Server.Tests;

/// <summary>
/// 주석 규칙(README "주석 규칙") 중 기계적으로 찾을 수 있는 것: 출처와 확정 표기, 프로토콜 버전 번호, 측정값, README 장 번호.
/// src 와 tests 의 .cs 파일과 appsettings 파일에서 // 뒤의 주석을 검사한다(이 파일은 검사 문구가 있어 뺀다). Core/ 는 Core 저장소가 검사한다.
/// </summary>
public class CommentRuleTests
{
    private static readonly (Regex Pattern, string Why)[] Rules =
    {
        (new Regex(@"사용자 확정|기획 확정|기획 제안|\[(가정|확정|설계안|명세|TBD)"), "출처나 확정 표기(결정은 Core 의 GAME_DESIGN.md 나 커밋 메시지에 둔다)"),
        (new Regex(@"프로토콜 ?(버전 ?)?\d|\bv\d+\b"), "프로토콜 버전 번호(값은 ProtocolInfo.Version 에만 있다)"),
        (new Regex(@"\d+(\.\d+)? ?(ms|KB|MB)\b"), "측정값(기기와 코드에 따라 바뀐다)"),
        (new Regex(@"\d ?장(\W|의|$)"), "README 장 번호(장이 바뀌면 틀린다. 절 이름으로 가리킨다)"),
    };

    /// <summary>주석의 시작. 주소의 "://" 는 주석이 아니다.</summary>
    private static readonly Regex CommentStart = new("(?<!:)//");

    [Fact]
    public void Comments_HaveNoMarkersVersionsMeasurementsOrReadmeChapters()
    {
        string root = RepositoryRoot();
        var found = new List<string>();

        foreach (string file in CheckedFiles(root))
        {
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                Match comment = CommentStart.Match(lines[i]);
                if (!comment.Success)
                    continue;

                foreach ((Regex pattern, string why) in Rules)
                {
                    if (pattern.IsMatch(lines[i][comment.Index..]))
                        found.Add($"{Path.GetRelativePath(root, file)}:{i + 1}: {why}: {lines[i].Trim()}");
                }
            }
        }

        Assert.True(found.Count == 0, "주석 규칙(README \"주석 규칙\")에 어긋나는 주석이 있다.\n" + string.Join("\n", found));
    }

    /// <summary>src 와 tests 의 .cs 파일과 appsettings 파일. 빌드 결과물(bin, obj)은 뺀다.</summary>
    private static IEnumerable<string> CheckedFiles(string root)
    {
        foreach (string folder in new[] { "src", "tests" })
        {
            foreach (string file in Directory.EnumerateFiles(Path.Combine(root, folder), "*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(file);
                bool source = name.EndsWith(".cs", StringComparison.Ordinal)
                    || (name.StartsWith("appsettings", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal));
                bool buildOutput = Path.GetRelativePath(root, file)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => part is "bin" or "obj");
                if (source && !buildOutput && name != nameof(CommentRuleTests) + ".cs")
                    yield return file;
            }
        }
    }

    /// <summary>
    /// MiniChess.Server.sln 이 있는 폴더. 빌드 출력 폴더는 -o 로 저장소 밖에 둘 수 있으므로 이 소스 파일의 위치에서 먼저 찾고,
    /// 소스 경로가 기록되지 않은 빌드면 실행 폴더에서 찾는다.
    /// </summary>
    private static string RepositoryRoot([CallerFilePath] string thisFile = "")
    {
        foreach (string? start in new[] { Path.GetDirectoryName(thisFile), AppContext.BaseDirectory })
        {
            if (string.IsNullOrEmpty(start))
                continue;

            for (var directory = new DirectoryInfo(start); directory != null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "MiniChess.Server.sln")))
                    return directory.FullName;
            }
        }

        throw new InvalidOperationException("MiniChess.Server.sln 이 있는 저장소 루트를 찾지 못했다.");
    }
}
