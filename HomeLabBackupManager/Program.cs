using HomeLabBackupManager.Components;
using HomeLabBackupManager.Data;
using HomeLabBackupManager.Data.Models;
using HomeLabBackupManager.Services.Execution;
using HomeLabBackupManager.Services.Scheduling;
using HomeLabBackupManager.Services.Secrets;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager;

/// <summary>
/// The entry point of the program.
/// </summary>
static class Program
{
    /// <summary>
    ///     Inits and runs the web application.
    /// 
    ///     Everything before the building of the site configures aspects of the webapp BEFORE any sort of HTTP req hits the application.
    ///     In short, this is configuring the backbone of the webapp, to ensure it can properly handle all HTTP reqs.
    /// 
    ///     Everything after the building of the sit configures how the webapp should handle any sort of HTTP req.
    ///     In short, this section is now given the built webapp service, and now manages how any and all HTTP reqs should be handled.
    /// </summary>
    /// <param name="args">
    ///     CMD-line args (if any are passed).
    /// </param>
    public static async Task Main(string[] args)
    {
        string dbPath = Path.Combine(AppDbContext.GetAppDataDirectory(), "backups.db");
        WebApplicationBuilder builder = PreBuildConfiguration(args, dbPath);

        // Everything ABOVE this is PRE-BUILD.
        WebApplication app = builder.Build();
        // Everything BELOW this is POST-BUILD.

        await PostBuildConfiguration(app);
        MapHealthCheckerEndpoint(app, dbPath);

        if (app.Environment.IsDevelopment())
        {
            // Nothing for now. Leaving this here, for DEV stuff in the future.
        }

        await app.RunAsync();
    }

    /// <summary>
    ///     Setups the DI containers (dependencies), config, and the ENV for the web application.
    ///     Basically ensures that the program can actually take in client HTTP reqs.
    /// </summary>
    /// <param name="args">CMD-line args (if any are passed).</param>
    /// <param name="dbPath">
    ///     The path of the filesystem to the SQLite DB.
    ///     Allows the program to actually access the DB, to do stuff like managing jobs configs, logs, etc.
    /// </param>
    /// <returns>The WebApplicationBuilder, ready to now be built.</returns>
    static WebApplicationBuilder PreBuildConfiguration(string[] args, string dbPath)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();

        // The following config allows for this project to be reverse-proxied. 
        builder.Services.Configure<ForwardedHeadersOptions>
        (
            options =>
                {
                    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor |     // Forwards client's IP (instead of proxy IP).
                        ForwardedHeaders.XForwardedProto;                           // Forwards OG schema (instead of proxy, which is always http).
                }
        );

        builder.Services.AddDbContextFactory<AppDbContext>
        (
            options => options.UseSqlite($"Data Source={dbPath}")
        );

        // Singleton registration.
        // The following services are either:
        //  - Stateless.
        //  - Stateful, but via the design of the program, should only ever need 1 instance of such a service.
        builder.Services.AddSingleton<PassSecretService>();
        builder.Services.AddSingleton<ProcessRunner>();
        builder.Services.AddSingleton<BackupGuardService>();
        builder.Services.AddSingleton<ResticRunner>();
        builder.Services.AddSingleton<RcloneWatchdog>();
        builder.Services.AddSingleton<RunStateBroadcaster>();
        builder.Services.AddSingleton<BackupOrchestrator>();

        // Background service registration.
        // This service is gonna be continually running in the background
        // (constantly "pinging" for when a scheduled job needs to run.)
        builder.Services.AddHostedService<BackupSchedulerService>();

        return builder;
    }

    /// <summary>
    ///     With the site now built, this func is essenitally a logic gate for how all HTTP reqs should get handled.
    ///     
    ///     The 2 main HTTP reqs this func handles for now are the following:
    ///     <list type="bullet">
    ///         <item>Static resources.</item>
    ///         <item>The entire Blazor UI (the stuff the client actually will be interacting with).</item>
    ///     </list>
    /// 
    ///     DEV endpoints are also handled, but that is managed in <see cref="MapHealthCheckerEndpoint">MapHealthCheckerEndpoint</see>.
    /// </summary>
    /// <param name="app">The configured WebApplication.</param>
    static async Task PostBuildConfiguration(WebApplication app)
    {
        // Prepare the local filesystem & DB.
        await AppDbContext.InitializeAsync
        (
            app.Services.GetRequiredService<IDbContextFactory<AppDbContext>>()
        ); 
        // Only rly useful in an event of a crash; Basically "recovers" the server if it ever un-expectedly shuts down.
        await app.Services.GetRequiredService<BackupOrchestrator>().MarkInterruptedRunsAsync();

        app.UseForwardedHeaders();

        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);      // Properly renders errors to the "/Error" page.
            app.UseHsts();                                                      // Enforce HTTPS
        }

        // Any 404/4xx/5xx response will get u re-directed to the "/not-found" page.
        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        // CSRF token validation.
        app.UseAntiforgery();

        app.MapStaticAssets();                                          // Handles any static resources (like the web icon or smth).
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode(); // For the actual pages tho, "App.razor" is now the entry point for all UI Rendering.
    }

    /// <summary>
    ///     Health-Checker API DEV endpoint. Mainly used for debugging purposes; Used to check if the site is healthy or not.
    /// </summary>
    /// <param name="app">The website that this func will be health-checking.</param>
    /// <param name="dbPath">
    ///     The path of the filesystem to the SQLite DB.
    ///     For this func, primarily there to just list WHERE the DB is.
    /// </param>
    /// <remarks>
    ///     To run this, run this in the CLI: <c>curl https://[SERVICE-ENDPOINT-IP]/api/health | jq .</c>
    /// </remarks>
    static void MapHealthCheckerEndpoint(WebApplication app, string dbPath)
    {
        app.MapGet("/api/health", async 
        (
            IDbContextFactory<AppDbContext> dbFactory,      // Make sure the DB is reachable.
            PassSecretService secrets,                      // Make sure `pass` is reachable.
            CancellationToken ct
        ) =>
        {
            await using AppDbContext db = await dbFactory.CreateDbContextAsync(ct);
            AppSettings settings        = await db.AppSettings.FirstAsync(s => s.Id == 1, ct);
            SystemHealthReport health   = await secrets.GetSystemHealthAsync(settings.RcloneConfigPassEntry, ct);   // The actual health-checker func I have is called too.

            return Results.Ok(new
            {
                DatabasePath = dbPath,
                JobCount = await db.BackupJobs.CountAsync(ct),
                Settings = settings,
                Health = health
            });
        });

    }
}