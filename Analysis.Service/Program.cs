using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Analysis.Service;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var conn = builder.Configuration.GetConnectionString("Db") ?? "Data Source=analysis.db";
builder.Services.AddDbContext<AnalysisDb>(o => o.UseSqlite(conn));

var storeUrl = builder.Configuration["StoreUrl"] ?? "http://localhost:5001";
builder.Services.AddHttpClient("Store", c =>
{
    c.BaseAddress = new Uri(storeUrl);
    c.Timeout = TimeSpan.FromSeconds(15);
});

var app = builder.Build();

var dbPath = conn.Replace("Data Source=", "", StringComparison.OrdinalIgnoreCase).Trim();
if (Path.GetDirectoryName(dbPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<AnalysisDb>().Database.EnsureCreated();

app.UseSwagger();
app.UseSwaggerUI();

app.MapPost("/api/analyze", async (AnalyzeReq req, AnalysisDb db, IHttpClientFactory factory, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.StudentName) || string.IsNullOrWhiteSpace(req.AssignmentId) || req.ArtifactId == Guid.Empty)
        return Results.BadRequest(new { error = "Нужны StudentName, AssignmentId и ArtifactId." });

    byte[] fileBytes;
    try
    {
        var client = factory.CreateClient("Store");
        using var resp = await client.GetAsync($"/api/files/{req.ArtifactId}", ct);
        if (!resp.IsSuccessStatusCode)
            return Results.Json(new { error = $"Store вернул {(int)resp.StatusCode} при чтении артефакта." }, statusCode: (int)resp.StatusCode);

        fileBytes = await resp.Content.ReadAsByteArrayAsync(ct);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "Store Service недоступен." }, statusCode: 503);
    }

    var res = BuildAnalyzer.Analyze(req.FileName, fileBytes);
    var now = DateTime.UtcNow;

    var submission = new Submission
    {
        Id = Guid.NewGuid(),
        StudentName = req.StudentName.Trim(),
        AssignmentId = req.AssignmentId.Trim(),
        ArtifactId = req.ArtifactId,
        FileName = req.FileName,
        SubmittedAtUtc = now
    };

    var report = new BuildReport
    {
        Id = Guid.NewGuid(),
        SubmissionId = submission.Id,
        IsBuildSuccess = res.IsBuildSuccess,
        Status = res.Status,
        Summary = res.Summary,
        ChecksPassedJson = JsonSerializer.Serialize(res.ChecksPassed),
        IssuesJson = JsonSerializer.Serialize(res.Issues),
        VisualCard = res.VisualCard,
        AnalyzedAtUtc = now
    };

    db.Submissions.Add(submission);
    db.Reports.Add(report);
    await db.SaveChangesAsync(ct);

    return Results.Ok(ToDto(submission, report));
});

app.MapGet("/api/assignments/{assignmentId}/reports", async (string assignmentId, AnalysisDb db, CancellationToken ct) =>
{
    var id = assignmentId.Trim();
    var rows = await (
        from s in db.Submissions.AsNoTracking()
        join r in db.Reports.AsNoTracking() on s.Id equals r.SubmissionId
        where s.AssignmentId == id
        orderby s.SubmittedAtUtc descending
        select new { s, r }
    ).ToListAsync(ct);

    var dtos = rows.Select(x => ToDto(x.s, x.r)).ToList();
    return Results.Ok(new
    {
        assignmentId = id,
        totalSubmissions = dtos.Count,
        greenBuilds = dtos.Count(x => x.IsBuildSuccess),
        redBuilds = dtos.Count(x => !x.IsBuildSuccess),
        reports = dtos
    });
});

app.MapGet("/api/reports/{reportId:guid}/card", async (Guid reportId, AnalysisDb db, CancellationToken ct) =>
{
    var report = await db.Reports.AsNoTracking().FirstOrDefaultAsync(r => r.Id == reportId, ct);
    return report is null
        ? Results.NotFound(new { error = $"Отчёт {reportId} не найден." })
        : Results.Text(report.VisualCard, "text/plain; charset=utf-8");
});

app.Run();

static ReportDto ToDto(Submission s, BuildReport r) => new(
    r.Id, s.Id, s.StudentName, s.AssignmentId, s.ArtifactId, s.FileName,
    r.IsBuildSuccess, r.Status, r.Summary,
    JsonSerializer.Deserialize<List<string>>(r.ChecksPassedJson) ?? [],
    JsonSerializer.Deserialize<List<string>>(r.IssuesJson) ?? [],
    r.AnalyzedAtUtc, s.SubmittedAtUtc
);

record AnalyzeReq(string StudentName, string AssignmentId, Guid ArtifactId, string FileName);

record ReportDto(
    Guid ReportId, Guid SubmissionId, string StudentName, string AssignmentId,
    Guid ArtifactId, string FileName, bool IsBuildSuccess, string Status,
    string Summary, List<string> ChecksPassed, List<string> Issues,
    DateTime AnalyzedAtUtc, DateTime SubmittedAtUtc
);

sealed class AnalysisDb(DbContextOptions<AnalysisDb> options) : DbContext(options)
{
    public DbSet<Submission> Submissions => Set<Submission>();
    public DbSet<BuildReport> Reports => Set<BuildReport>();
}

sealed class Submission
{
    public Guid Id { get; set; }
    public string StudentName { get; set; } = "";
    public string AssignmentId { get; set; } = "";
    public Guid ArtifactId { get; set; }
    public string FileName { get; set; } = "";
    public DateTime SubmittedAtUtc { get; set; }
}

sealed class BuildReport
{
    public Guid Id { get; set; }
    public Guid SubmissionId { get; set; }
    public bool IsBuildSuccess { get; set; }
    public string Status { get; set; } = "RED";
    public string Summary { get; set; } = "";
    public string ChecksPassedJson { get; set; } = "[]";
    public string IssuesJson { get; set; } = "[]";
    public string VisualCard { get; set; } = "";
    public DateTime AnalyzedAtUtc { get; set; }
}