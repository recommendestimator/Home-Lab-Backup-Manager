using HomeLabBackupManager.Components;
using HomeLabBackupManager.Data;
using HomeLabBackupManager.Data.Models;
using HomeLabBackupManager.Services.Execution;
using HomeLabBackupManager.Services.Scheduling;
using HomeLabBackupManager.Services.Secrets;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
});

var dbPath = Path.Combine(AppDbContext.GetAppDataDirectory(), "backups.db");
builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

builder.Services.AddSingleton<PassSecretService>();
builder.Services.AddSingleton<ProcessRunner>();
builder.Services.AddSingleton<BackupGuardService>();
builder.Services.AddSingleton<ResticRunner>();
builder.Services.AddSingleton<RcloneWatchdog>();
builder.Services.AddSingleton<RunStateBroadcaster>();
builder.Services.AddSingleton<BackupOrchestrator>();
builder.Services.AddHostedService<BackupSchedulerService>();

var app = builder.Build();

await AppDbContext.InitializeAsync(app.Services.GetRequiredService<IDbContextFactory<AppDbContext>>());
await app.Services.GetRequiredService<BackupOrchestrator>().MarkInterruptedRunsAsync();

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.MapGet("/api/health", async (
    IDbContextFactory<AppDbContext> dbFactory,
    PassSecretService secrets,
    CancellationToken ct) =>
{
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var settings = await db.AppSettings.FirstAsync(s => s.Id == 1, ct);
    var health = await secrets.GetSystemHealthAsync(settings.RcloneConfigPassEntry, ct);

    return Results.Ok(new
    {
        DatabasePath = dbPath,
        JobCount = await db.BackupJobs.CountAsync(ct),
        Settings = settings,
        Health = health
    });
});

if (app.Environment.IsDevelopment())
{
    app.MapPost("/api/dev/smoke-test-orchestrator", async (
        IDbContextFactory<AppDbContext> dbFactory,
        PassSecretService secrets,
        ResticRunner restic,
        BackupOrchestrator orchestrator,
        CancellationToken ct) =>
    {
        var root = Path.Combine(Path.GetTempPath(), "hlbm-orch-smoke");
        var src = Path.Combine(root, "source");
        var repo = Path.Combine(root, "restic-repo");
        var marker = Path.Combine(src, ".marker");

        Directory.CreateDirectory(src);
        await File.WriteAllTextAsync(marker, "ok", ct);
        await File.WriteAllTextAsync(Path.Combine(src, "data.txt"), $"run {DateTimeOffset.Now:O}", ct);

        // Uses your existing pass entry purely to test end-to-end pass -> restic -> SQLite -> log file
        var passEntry = "restic/repo-pass";
        var initRes = await restic.InitializeRepoFromPassAsync(repo, passEntry, ct: ct);
        if (!initRes.Success)
            return Results.BadRequest(new { Error = initRes.Message });

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var job = await db.BackupJobs.FirstOrDefaultAsync(j => j.Slug == "smoke-orch", ct);
        if (job is null)
        {
            job = new BackupJob
            {
                Name = "Orchestrator Smoke Test",
                Slug = "smoke-orch",
                Enabled = false, // disabled so scheduler won't fire it
                SourcePath = src,
                RequiredFiles = marker,
                PreBackupHookCommand = "echo 'pre-hook ok'",
                LocalRepoPath = repo,
                ResticPassEntry = passEntry,
                RemoteSyncEnabled = false,
                CronExpression = "0 3 * * *"
            };
            db.BackupJobs.Add(job);
            await db.SaveChangesAsync(ct);
        }

        var run = await orchestrator.ExecuteJobAsync(job.Id, BackupTrigger.Manual, ct);
        var nextScheduled = BackupSchedulerService.GetNextOccurrenceLocal(job.CronExpression, "America/New_York");
        var logText = run?.LogFilePath is not null && File.Exists(run.LogFilePath)
            ? await File.ReadAllTextAsync(run.LogFilePath, ct)
            : null;

        // Clean up the temporary test job from SQLite so your DB stays clean
        db.BackupJobs.Remove(job);
        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            RunStatus = run?.Status.ToString(),
            Phase = run?.CurrentPhase.ToString(),
            Summary = run?.Summary,
            Error = run?.ErrorMessage,
            LogFilePath = run?.LogFilePath,
            NextScheduledLocal = nextScheduled,
            LogPreview = logText
        });
    });
}

app.Run();