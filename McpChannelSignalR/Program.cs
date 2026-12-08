using Infrastructure.Extensions;
using Mcp.Hosting;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Dictation;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Modules;
using McpChannelSignalR.Settings;
using McpChannelSignalR.VoiceMode;

var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.BindSettings<ChannelSettings>();
builder.Services.ConfigureChannel(settings);
builder.Services.AddDeploymentCors(settings.Cors);

var app = builder.Build();
app.UseCors();
// Voice mode's listen is a WebSocket of its own beside the hub's.
app.UseWebSockets();
app.MapHub<ChatHub>("/hubs/chat");
AttachmentEndpoints.Map(app);
DictationEndpoints.Map(app);
VoiceModeEndpoints.Map(app);
app.MapMcp("/mcp");

await app.RunAsync();