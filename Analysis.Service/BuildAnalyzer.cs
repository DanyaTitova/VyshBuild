using System.IO.Compression;
using System.Text;

namespace Analysis.Service;

public sealed record AnalysisResult(
    bool IsBuildSuccess,
    string Status,
    string Summary,
    List<string> ChecksPassed,
    List<string> Issues,
    string VisualCard
);

public static class BuildAnalyzer
{
    private static readonly string[] Manifests =
        [".csproj", ".sln", "cmakelists.txt", "makefile", "pom.xml", "build.gradle", "package.json", "cargo.toml", "go.mod", "requirements.txt"];

    private static readonly string[] EntryPoints =
        ["program.cs", "main.cpp", "main.c", "main.py", "app.py", "main.java", "main.go", "main.rs", "index.js", "index.ts"];

    private static readonly string[] CodeExts =
        [".cs", ".cpp", ".c", ".h", ".hpp", ".py", ".java", ".kt", ".go", ".rs", ".js", ".ts"];

    private static readonly string[] Noise =
        ["readme", "readme.md", "readme.txt", ".ds_store", "thumbs.db", ".gitignore"];

    public static AnalysisResult Analyze(string fileName, byte[] bytes)
    {
        var passed = new List<string>();
        var issues = new List<string>();

        if (bytes.Length == 0)
        {
            issues.Add("Файл пустой (0 байт).");
            return Finish(false, "Красный билд: пустой файл", fileName, 0, passed, issues);
        }

        passed.Add($"Размер файла: {bytes.Length} байт.");
        var ext = Path.GetExtension(fileName).ToLowerInvariant();

        if (ext == ".zip")
            return AnalyzeZip(fileName, bytes, passed, issues);

        if (CodeExts.Contains(ext))
        {
            var text = Encoding.UTF8.GetString(bytes);
            if (string.IsNullOrWhiteSpace(text))
            {
                issues.Add("Файл исходного кода пуст.");
                return Finish(false, "Красный билд: пустой исходник", fileName, bytes.Length, passed, issues);
            }

            passed.Add($"Обнаружен исходный файл ({ext}).");
            var name = Path.GetFileName(fileName).ToLowerInvariant();
            var hasEntry = EntryPoints.Contains(name) || text.Contains("Main(") || text.Contains("main(");

            if (hasEntry) passed.Add("Найдена точка входа.");
            else issues.Add("Не найдена точка входа (main / Program.cs).");

            var ok = issues.Count == 0;
            return Finish(ok, ok ? "Зелёный билд: одиночный исходник корректен." : "Красный билд: нет точки входа.", fileName, bytes.Length, passed, issues);
        }

        issues.Add($"Неподдерживаемый формат '{ext}'. Ожидается .zip или файл исходного кода.");
        return Finish(false, "Красный билд: неподдерживаемый формат", fileName, bytes.Length, passed, issues);
    }

    private static AnalysisResult AnalyzeZip(string fileName, byte[] bytes, List<string> passed, List<string> issues)
    {
        List<string> files;
        try
        {
            using var ms = new MemoryStream(bytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            files = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).Select(e => e.FullName).ToList();
        }
        catch (InvalidDataException)
        {
            issues.Add("Архив повреждён или не является ZIP.");
            return Finish(false, "Красный билд: битый ZIP-архив", fileName, bytes.Length, passed, issues);
        }

        var meaningful = files.Where(f => !Noise.Contains(Path.GetFileName(f).ToLowerInvariant())).ToList();
        if (meaningful.Count == 0)
        {
            issues.Add("Архив пуст или содержит только README / служебные файлы.");
            return Finish(false, "Красный билд: архив без кода (только README)", fileName, bytes.Length, passed, issues);
        }

        passed.Add($"Валидный ZIP, осмысленных файлов: {meaningful.Count}.");

        var hasCode = meaningful.Any(f => CodeExts.Contains(Path.GetExtension(f).ToLowerInvariant()));
        var hasManifest = meaningful.Any(f =>
        {
            var n = Path.GetFileName(f).ToLowerInvariant();
            return Manifests.Any(m => m.StartsWith('.') ? n.EndsWith(m) : n == m);
        });
        var hasEntry = meaningful.Any(f => EntryPoints.Contains(Path.GetFileName(f).ToLowerInvariant()));

        if (hasCode) passed.Add("Найдены исходные коды.");
        else issues.Add("В архиве не найдены файлы исходного кода.");

        if (hasManifest) passed.Add("Найден файл сборки/конфигурации (.csproj, CMakeLists.txt, Makefile и др.).");
        else issues.Add("Не найден манифест проекта/сборки.");

        if (hasEntry) passed.Add("Найдена точка входа (Program.cs / main).");
        else issues.Add("Не найдена типовая точка входа.");

        var ok = hasCode && (hasManifest || hasEntry);
        var summary = ok ? "Зелёный билд: проект готов к сборке." : "Красный билд: недостаточно признаков собираемого проекта.";
        return Finish(ok, summary, fileName, bytes.Length, passed, issues);
    }

    private static AnalysisResult Finish(bool ok, string summary, string fileName, long size, List<string> passed, List<string> issues)
    {
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"  ВЫШBUILD REPORT  |  {(ok ? "[GREEN BUILD]" : "[RED BUILD]")}");
        sb.AppendLine("============================================================");
        sb.AppendLine($"  Файл: {fileName} ({size} B)");
        sb.AppendLine($"  Итог: {summary}");
        sb.AppendLine("------------------------------------------------------------");
        sb.AppendLine("  Пройденные проверки:");
        if (passed.Count == 0) sb.AppendLine("    - (нет)");
        else foreach (var p in passed) sb.AppendLine($"    [+] {p}");
        sb.AppendLine("------------------------------------------------------------");
        sb.AppendLine("  Проблемы:");
        if (issues.Count == 0) sb.AppendLine("    - Критических замечаний нет.");
        else foreach (var i in issues) sb.AppendLine($"    [-] {i}");
        sb.AppendLine("============================================================");

        return new AnalysisResult(ok, ok ? "GREEN" : "RED", summary, passed, issues, sb.ToString());
    }
}