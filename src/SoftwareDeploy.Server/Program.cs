using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Server.Data;
using SoftwareDeploy.Server.Endpoints;
using SoftwareDeploy.Server.Services;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
});

builder.Services.AddWindowsService(o => o.ServiceName = "SoftwareDeployServer");

var section = builder.Configuration.GetSection(DeployOptions.Section);
builder.Services.Configure<DeployOptions>(section);
var deploy = section.Get<DeployOptions>() ?? new DeployOptions();

var dataPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, deploy.DataPath));
Directory.CreateDirectory(dataPath);

builder.Services.AddDbContext<DeployDb>(o => o.UseSqlite($"Data Source={Path.Combine(dataPath, "deploy.db")};Cache=Shared"));
builder.Services.AddSingleton(new PackageStorage(Path.Combine(dataPath, "packages")));
builder.Services.AddSingleton<AgentConnections>();
builder.Services.AddSingleton<AdminEvents>();
builder.Services.AddSingleton<InventoryService>();
builder.Services.AddSingleton<DeviceRegistry>();
builder.Services.AddSingleton<StatePushQueue>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StatePushQueue>());
builder.Services.AddHostedService<DirectoryRefreshService>();
if (deploy.ActiveDirectory.Enabled)
    builder.Services.AddSingleton<IDirectoryService, ActiveDirectoryService>();
else
    builder.Services.AddSingleton<IDirectoryService, NullDirectoryService>();

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = 16L * 1024 * 1024 * 1024;
    o.ValueLengthLimit = 1024 * 1024;
});

// Kerberos/NTLM: агенты входят машинной учётной записью, администраторы — своей доменной.
builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy(AgentEndpoints.Policy, p => p.RequireAssertion(ctx =>
        deploy.DevMode || AgentIdentity.IsMachineAccount(ctx.User)));

    o.AddPolicy(AdminEndpoints.Policy, p => p.RequireAssertion(ctx =>
    {
        if (deploy.DevMode) return true;
        if (ctx.User.Identity?.IsAuthenticated != true) return false;
        if (AgentIdentity.IsMachineAccount(ctx.User)) return false;
        if (deploy.AdminGroups.Length == 0) return true;
        return deploy.AdminGroups.Any(g => g.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)
            ? ctx.User.HasClaim(c => c.Type == ClaimTypes.GroupSid && string.Equals(c.Value, g, StringComparison.OrdinalIgnoreCase))
            : ctx.User.IsInRole(g));
    }));
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<DeployDb>();
    db.EnsureSchema();
    db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
}

var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
if (deploy.DevMode)
    log.LogWarning("ВКЛЮЧЁН DevMode: консоль доступна без авторизации, агенты могут представляться любым именем. Не используйте в продакшене!");
if (!deploy.DevMode && deploy.AdminGroups.Length == 0)
    log.LogWarning("Deploy:AdminGroups не задан — консоль доступна любому пользователю домена. Укажите группу администраторов.");
log.LogInformation("Данные: {Path}", dataPath);

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapAgentApi();
app.MapAdminApi();
app.MapAgentUpdateApi();
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

app.Run();
