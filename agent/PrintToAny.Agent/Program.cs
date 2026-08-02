using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using PrintToAny.Agent;

// Runs as a Windows service under LocalSystem. SYSTEM is required to read other
// users' spooled jobs, and it is why no per-user credential is involved anywhere
// in capture.
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "PrintToAnyAgent";
});

// Config precedence: appsettings.json, then a machine-local override that the
// installer writes and ACLs to SYSTEM (it holds the API key), then environment.
builder.Configuration
    .AddJsonFile(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                     "PrintToAny", "agent.json"),
        optional: true, reloadOnChange: true)
    .AddEnvironmentVariables("PRINTTOANY_");

builder.Services.Configure<AgentOptions>(
    builder.Configuration.GetSection(AgentOptions.SectionName));

builder.Services.AddHttpClient<JobUploader>();
builder.Services.AddHostedService<CaptureWorker>();

if (WindowsServiceHelpers.IsWindowsService())
{
    builder.Logging.AddEventLog(settings => settings.SourceName = "PrintToAnyAgent");
}

var host = builder.Build();
await host.RunAsync();
