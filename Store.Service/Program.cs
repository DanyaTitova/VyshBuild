using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var conn = builder.Configuration.GetConnectionString("Db") ?? "Data Source=store.db";
builder.Services.AddDbContext<StoreDb>(o => o.UseSqlite(conn));

var app = builder.Build();

var dbPath = conn.Replace("Data Source=", "", StringComparison.OrdinalIgnoreCase).Trim();
if (Path.GetDirectoryName(dbPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<StoreDb>().Database.EnsureCreated();

app.UseSwagger();
app.UseSwaggerUI();

var storageRoot = app.Configuration["StoragePath"] ?? "storage";
Directory.CreateDirectory(storageRoot);

app.MapPost("/api/files", async (IFormFile? file, StoreDb db, CancellationToken ct) =>
{
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "Файл отсутствует или пуст." });

    var id = Guid.NewGuid();
    var origName = Path.GetFileName(file.FileName);
    var storedName = $"{id:N}{Path.GetExtension(origName)}";
    var fullPath = Path.Combine(storageRoot, storedName);

    await using (var fs = File.Create(fullPath))
        await file.CopyToAsync(fs, ct);

    var record = new ArtifactRecord
    {
        Id = id,
        OriginalFileName = origName,
        StoredFileName = storedName,
        ContentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
        SizeBytes = file.Length,
        UploadedAtUtc = DateTime.UtcNow
    };

    db.Artifacts.Add(record);
    await db.SaveChangesAsync(ct);

    return Results.Created($"/api/files/{id}", new
    {
        artifactId = record.Id,
        fileName = record.OriginalFileName,
        sizeBytes = record.SizeBytes,
        uploadedAtUtc = record.UploadedAtUtc
    });
}).DisableAntiforgery();

app.MapGet("/api/files/{id:guid}", async (Guid id, StoreDb db, CancellationToken ct) =>
{
    var record = await db.Artifacts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
    if (record is null)
        return Results.NotFound(new { error = $"Артефакт {id} не найден." });

    var fullPath = Path.Combine(storageRoot, record.StoredFileName);
    if (!File.Exists(fullPath))
        return Results.Problem("Файл отсутствует на диске.", statusCode: 500);

    return Results.File(fullPath, record.ContentType, record.OriginalFileName);
});

app.Run();

sealed class StoreDb(DbContextOptions<StoreDb> options) : DbContext(options)
{
    public DbSet<ArtifactRecord> Artifacts => Set<ArtifactRecord>();
}

sealed class ArtifactRecord
{
    public Guid Id { get; set; }
    public string OriginalFileName { get; set; } = "";
    public string StoredFileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public DateTime UploadedAtUtc { get; set; }
}