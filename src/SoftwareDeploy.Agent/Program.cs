using SoftwareDeploy.Agent;

// Служебный режим: этот же exe заменяет файл службы при обновлении агента.
if (args is [UpdateApplier.Argument, var planPath]) return UpdateApplier.Run(planPath);

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Services.AddWindowsService(o => o.ServiceName = AgentUpdater.ServiceName);
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.Section));

var opts = builder.Configuration.GetSection(AgentOptions.Section).Get<AgentOptions>() ?? new AgentOptions();
builder.Logging.AddProvider(new FileLoggerProvider(opts.LogDirectory));

builder.Services.AddSingleton<ServerClient>();
builder.Services.AddSingleton<StatusReporter>();
builder.Services.AddSingleton<InventoryMonitor>();
builder.Services.AddSingleton<Detector>();
builder.Services.AddSingleton<PackageCache>();
builder.Services.AddSingleton<InstallerRunner>();
builder.Services.AddSingleton<DeploymentEngine>();
builder.Services.AddSingleton<AgentUpdater>();
builder.Services.AddHostedService<AgentWorker>();

builder.Build().Run();
return 0;
