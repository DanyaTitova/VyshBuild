using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var storeUrl = builder.Configuration["StoreUrl"] ?? "http://localhost:5001";
var analysisUrl = builder.Configuration["AnalysisUrl"] ?? "http://localhost:5002";

builder.Services.AddHttpClient("Store", c => { c.BaseAddress = new Uri(storeUrl); c.Timeout = TimeSpan.FromSeconds(15); });
builder.Services.AddHttpClient("Analysis", c => { c.BaseAddress = new Uri(analysisUrl); c.Timeout = TimeSpan.FromSeconds(15); });

var app = builder.Build();
app.UseSwagger();
app.UseSwaggerUI();

var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);

app.MapPost("/api/submissions", async (
    [FromForm] string studentName,
    [FromForm] string assignmentId,
    IFormFile? file,
    IHttpClientFactory factory,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(studentName) || string.IsNullOrWhiteSpace(assignmentId) || file is null || file.Length == 0)
        return Results.BadRequest(new GatewayError("ValidationError", "Gateway", "Укажите studentName, assignmentId и непустой файл."));

    // 1. Сохраняем артефакт в Store.Service
    StoreResp uploaded;
    try
    {
        var store = factory.CreateClient("Store");
        using var form = new MultipartFormDataContent();
        await using var stream = file.OpenReadStream();
        using var sc = new StreamContent(stream);
        sc.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType);
        form.Add(sc, "file", file.FileName);

        using var resp = await store.PostAsync("/api/files", form, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return Results.Json(new GatewayError("StoreError", "Store.Service", $"Store вернул {(int)resp.StatusCode}: {body}"), statusCode: 502);

        uploaded = JsonSerializer.Deserialize<StoreResp>(body, jsonOpts)!;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return Results.Json(new GatewayError("StoreUnavailable", "Store.Service", "Сервис хранения файлов (Store) недоступен."), statusCode: 503);
    }

    // 2. Запускаем синхронный анализ в Analysis.Service
    try
    {
        var analysis = factory.CreateClient("Analysis");
        var payload = JsonSerializer.Serialize(new
        {
            StudentName = studentName.Trim(),
            AssignmentId = assignmentId.Trim(),
            uploaded.ArtifactId,
            uploaded.FileName
        }, jsonOpts);

        using var resp = await analysis.PostAsync("/api/analyze", new StringContent(payload, Encoding.UTF8, "application/json"), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return Results.Json(new GatewayError("AnalysisError", "Analysis.Service",
                $"Файл сохранён (artifactId={uploaded.ArtifactId}), но Analysis вернул {(int)resp.StatusCode}.", uploaded.ArtifactId), statusCode: 502);

        var report = JsonSerializer.Deserialize<AnalysisResp>(body, jsonOpts)!;
        return Results.Ok(new
        {
            uploaded.ArtifactId,
            report.SubmissionId,
            report.ReportId,
            report.StudentName,
            report.AssignmentId,
            report.FileName,
            uploaded.SizeBytes,
            report.IsBuildSuccess,
            report.Status,
            report.Summary,
            report.ChecksPassed,
            report.Issues,
            visualCardUrl = $"/api/reports/{report.ReportId}/card",
            report.SubmittedAtUtc
        });
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return Results.Json(new GatewayError("AnalysisUnavailable", "Analysis.Service",
            $"Файл сохранён (artifactId={uploaded.ArtifactId}), но сервис анализа (Analysis) сейчас недоступен.", uploaded.ArtifactId), statusCode: 503);
    }
}).DisableAntiforgery();

app.MapGet("/api/assignments/{assignmentId}/reports", async (string assignmentId, IHttpClientFactory factory, CancellationToken ct) =>
{
    try
    {
        var analysis = factory.CreateClient("Analysis");
        using var resp = await analysis.GetAsync($"/api/assignments/{Uri.EscapeDataString(assignmentId)}/reports", ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return resp.IsSuccessStatusCode
            ? Results.Text(body, "application/json; charset=utf-8")
            : Results.Json(new GatewayError("AnalysisError", "Analysis.Service", body), statusCode: (int)resp.StatusCode);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return Results.Json(new GatewayError("AnalysisUnavailable", "Analysis.Service", "Сервис отчётов (Analysis) недоступен."), statusCode: 503);
    }
});

app.MapGet("/api/reports/{reportId:guid}/card", async (Guid reportId, IHttpClientFactory factory, CancellationToken ct) =>
{
    try
    {
        var analysis = factory.CreateClient("Analysis");
        using var resp = await analysis.GetAsync($"/api/reports/{reportId}/card", ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return resp.IsSuccessStatusCode
            ? Results.Text(body, "text/plain; charset=utf-8")
            : Results.Json(new GatewayError("ReportCardError", "Analysis.Service", body), statusCode: (int)resp.StatusCode);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return Results.Json(new GatewayError("AnalysisUnavailable", "Analysis.Service", "Сервис анализа недоступен."), statusCode: 503);
    }
});

app.MapGet("/api/files/{artifactId:guid}", async (Guid artifactId, IHttpClientFactory factory, CancellationToken ct) =>
{
    try
    {
        var store = factory.CreateClient("Store");
        var resp = await store.GetAsync($"/api/files/{artifactId}", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            resp.Dispose();
            return Results.Json(new GatewayError("StoreError", "Store.Service", err), statusCode: (int)resp.StatusCode);
        }

        var stream = await resp.Content.ReadAsStreamAsync(ct);
        var contentType = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        var fileName = resp.Content.Headers.ContentDisposition?.FileNameStar
                       ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                       ?? $"{artifactId}.bin";

        return Results.File(stream, contentType, fileName);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return Results.Json(new GatewayError("StoreUnavailable", "Store.Service", "Сервис хранения файлов (Store) недоступен."), statusCode: 503);
    }
});

app.Run();

record GatewayError(string ErrorCode, string FailedService, string Message, Guid? ArtifactId = null);
record StoreResp(Guid ArtifactId, string FileName, long SizeBytes, DateTime UploadedAtUtc);
record AnalysisResp(
    Guid ReportId, Guid SubmissionId, string StudentName, string AssignmentId,
    Guid ArtifactId, string FileName, bool IsBuildSuccess, string Status,
    string Summary, List<string> ChecksPassed, List<string> Issues,
    DateTime AnalyzedAtUtc, DateTime SubmittedAtUtc
);