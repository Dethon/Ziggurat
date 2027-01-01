using Mcp.Hosting;
using McpServerMail.Modules;
using McpServerMail.Settings;
using Microsoft.AspNetCore.Builder;

var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.BindSettings<MailSettings>();
builder.Services.ConfigureMail(settings);

var app = builder.Build();
app.MapMcp("/mcp");

await app.RunAsync();