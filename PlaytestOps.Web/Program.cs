using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Services;
using Microsoft.Data.Sqlite;
using PlaytestOps.Web.Bridge;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using System.Net;
using PlaytestOps.Web.Streaming;
using PlaytestOps.Web.Soaks;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Comparisons;
using PlaytestOps.Web.Pipelines;

var builder = WebApplication.CreateBuilder(args);
var demoProject = builder.Configuration["PlaytestOps:DemoProject"];
var demoMode = !string.IsNullOrWhiteSpace(demoProject);

// Add services to the container.
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
// Resolve the file against the content root so launching from another directory
// does not silently create a different database.
var sqlite = new SqliteConnectionStringBuilder(connectionString);
if (string.IsNullOrWhiteSpace(sqlite.DataSource) || sqlite.DataSource == ":memory:" || sqlite.Mode == SqliteOpenMode.Memory)
    throw new InvalidOperationException("Configure a persistent SQLite file for DefaultConnection.");
sqlite.DataSource = Path.GetFullPath(sqlite.DataSource, builder.Environment.ContentRootPath);
Directory.CreateDirectory(Path.GetDirectoryName(sqlite.DataSource)!);
builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(sqlite.ToString()));
builder.Services.AddScoped<IPlaytestService, PlaytestService>();
builder.Services.AddScoped<SoakComparisonReader>();
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.AddRazorPages();
builder.Services.AddAntiforgery(options => options.HeaderName = StreamingProtocol.AntiforgeryHeader);
builder.Services.AddBuildStreaming();
builder.Services.AddSingleton<SoakCoordinator>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<SoakCoordinator>());
builder.Services.AddSingleton<LoadCoordinator>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<LoadCoordinator>());
builder.Services.AddSingleton<BridgeRegistry>();
builder.Services.AddSingleton<SourceService>();
builder.Services.AddSingleton<IProjectSourceProvider>(provider => provider.GetRequiredService<SourceService>());
builder.Services.AddSingleton<VersionControlService>();
builder.Services.AddSingleton<IProjectVersionControlProvider>(provider => provider.GetRequiredService<VersionControlService>());
builder.Services.AddSingleton<BuildConfigurationService>();
builder.Services.AddSingleton<IProjectBuildConfigurationProvider>(provider => provider.GetRequiredService<BuildConfigurationService>());
builder.Services.AddScoped<CatalogService>();
builder.Services.AddScoped<RunService>();
builder.Services.AddSingleton<RunMonitor>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<RunMonitor>());
builder.Services.AddSingleton<BuildExecutionService>();
builder.Services.AddSingleton<BuildDeletionService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<BuildExecutionService>());
// A demo can be started from a checkout with real UVCS workspaces configured.
// Never start polling, resolve a real workspace or offer branch writes in this mode.
if (!demoMode)
{
    builder.Services.AddSingleton<PipelineSettings>();
    builder.Services.AddSingleton<IPipelineSource, UvcsPipelineSource>();
    builder.Services.AddSingleton<IPipelineActions, UnityPipelineActions>();
    builder.Services.AddHostedService<PipelineDetection>();
    builder.Services.AddHostedService<PipelineRunner>();
}
builder.Services.AddRateLimiter(options => {
    options.RejectionStatusCode = 429;
    options.AddPolicy("pair", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment() || builder.Configuration.GetValue<bool>("PlaytestOps:MigrateDatabase"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
}
string? demoBuild = null;
if (demoMode)
{
    try { demoBuild = await DemoRegistration.RegisterAsync(app.Services, demoProject!, app.Lifetime.ApplicationStopping); }
    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
    {
        Console.Error.WriteLine($"Arena startup failed. {ex.Message}");
        Environment.ExitCode = 1;
        return;
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

// Local Editor clients can use loopback HTTP without trusting a development certificate.
app.UseWhen(context => !StreamingEndpoints.IsLocalRequest(context) &&
    !(context.Request.Path.StartsWithSegments("/api/editor") &&
      context.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)),
    branch => branch.UseHttpsRedirection());

app.UseRouting();

app.UseAuthorization();
app.UseRateLimiter();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30), KeepAliveTimeout = TimeSpan.FromSeconds(20) });
app.MapEditorBridge();
app.MapBuildStreaming();
if (!demoMode) app.MapPipelines();
app.MapGet("/Runs", (HttpRequest request) => Results.LocalRedirect($"{request.PathBase}/History{request.QueryString}"));

app.MapStaticAssets();
app.MapRazorPages()
   .WithStaticAssets();

// The foreground launcher uses the listening event so slow first-run migrations cannot race the browser.
if (builder.Configuration.GetValue<bool>("PlaytestOps:OpenBrowser"))
{
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        var url = app.Urls.FirstOrDefault(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            uri.Scheme == "http" && uri.Host == "localhost" && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/");
        if (url is null) return;
        var launch = demoBuild == null ? url : $"{url.TrimEnd('/')}/Streaming?buildId={demoBuild}&players=2";
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(launch) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            app.Logger.LogWarning("Could not open a browser. Open {Address} manually.", launch);
        }
    });
}

app.Run();
