using HomeLabBackupManager.Components;
using HomeLabBackupManager.Data;
using HomeLabBackupManager.Data.Models;
using HomeLabBackupManager.Services.Execution;
using HomeLabBackupManager.Services.Secrets;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var dbPath = Path.Combine(AppDbContext.GetAppDataDirectory(), "backups.db");
builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

builder.Services.AddSingleton<PassSecretService>();
builder.Services.AddSingleton<ProcessRunner>();
builder.Services.AddSingleton<BackupGuardService>();
builder.Services.AddSingleton<ResticRunner>();

var app = builder.Build();

await AppDbContext.InitializeAsync(app.Services.GetRequiredService<IDbContextFactory<AppDbContext>>());

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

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
    app.MapPost("/api/dev/smoke-test-local", async (
        BackupGuardService guards,
        ResticRunner restic,
        CancellationToken ct) =>
    {
        var root = Path.Combine(Path.GetTempPath(), "hlbm-smoke");
        var src = Path.Combine(root, "source");
        var repo = Path.Combine(root, "restic-repo");
        var marker = Path.Combine(src, ".marker");

        Directory.CreateDirectory(src);
        await File.WriteAllTextAsync(marker, "ok", ct);
        await File.WriteAllTextAsync(Path.Combine(src, "sample.txt"), $"hello {DateTimeOffset.Now:O}", ct);
        await File.WriteAllTextAsync(Path.Combine(src, "ignored.tmp"), "skip me", ct);

        var testJob = new BackupJob
        {
            Name = "Smoke Test",
            Slug = "smoke-test",
            SourcePath = src,
            ExcludePatterns = "*.tmp",
            RequiredFiles = marker,
            PreBackupHookCommand = $"echo \"hook ran at $(date)\" > \"{Path.Combine(src, "hook-output.txt")}\"",
            AbortOnHookFailure = true,
            LocalRepoPath = repo,
            KeepDaily = 5,
            KeepWeekly = 2,
            KeepMonthly = 1,
            PruneDayOfWeek = DateTimeOffset.Now.DayOfWeek, // triggers prune on smoke test too
            PruneMaxUnusedPercent = 20
        };

        var logs = new List<string>();
        var guardRes = await guards.RunGuardsAsync(testJob, logs.Add, ct);
        var hookRes = await guards.RunPreBackupHookAsync(testJob, logs.Add, ct);

        const string tempPassword = "smoke-test-only-password";
        var initRes = await restic.InitializeRepoAsync(repo, tempPassword, logs.Add, ct);
        var resticRes = initRes.Success
            ? await restic.RunLocalBackupWithPasswordAsync(testJob, tempPassword, DateTimeOffset.Now, logs.Add, ct)
            : new ResticPhaseResult(false, null, null, initRes.Message);

        return Results.Ok(new
        {
            GuardsPassed = guardRes.AllPassed,
            HookSucceeded = hookRes.Succeeded,
            RepoInit = initRes,
            Restic = resticRes,
            Logs = logs
        });
    });
}

app.Run();