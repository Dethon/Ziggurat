using System.Text.Json;
using Domain.Apps;
using Domain.DTOs;
using Domain.Security;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;

namespace Agent.App;

// A built app's reads and writes, forwarded by the apps server, its one caller. On the deployment's
// network alone: the proxy routes nothing under /internal (DeploymentConformanceTests). Two things are
// believed and nothing else: the apps server's own credential, the one the agent already holds for the
// apps server it dials (sharedServers.apps), which carries the app — its id, building agent, reads and
// writes; and the viewer's `apps` assertion, which alone says who reads or writes, of which household —
// or, for a check, the call token this agent signed for the tool call that ran it, naming the person
// whose turn that was.
//
// A value answers 200 (the tool's JSON, a blob's bytes, or what a run's action printed and how it
// ended); the tools' envelope answers 422; a caller not believed, 401.
public static class AppCallsApi
{
    public static void MapAppCalls(this IEndpointRouteBuilder app) =>
        app.MapPost($"{AppCalls.AgentPath}/{{operation}}", async (
            HttpContext http, string operation, McpCredentials credentials, SharedServers shared, AppCallRunner reader,
            ILoggerFactory loggers) =>
        {
            var ct = http.RequestAborted;
            if (!FromTheAppsServer(http.Request, credentials, shared))
            {
                loggers.CreateLogger(nameof(AppCallsApi))
                    .LogWarning("Refused an app call: the caller did not present the apps server's credential");
                return Results.Unauthorized();
            }

            // Read only once the caller is believed, so nothing it sent is looked at before.
            AppCallRequest? request;
            try
            {
                request = await http.Request.ReadFromJsonAsync<AppCallRequest>(ct);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null)
            {
                return Results.BadRequest();
            }

            var checkCall = http.Request.Headers[AppCalls.CheckCallTokenHeader] is [{ Length: > 0 } token] ? token : null;
            return await reader.AnswerAsync(AssertionVerifier.AssertionOf(http.Request.Headers), checkCall, operation, request, ct) switch
            {
                null => Results.Unauthorized(),
                AppCallAnswer.Bytes bytes => Results.Bytes(bytes.Content, "application/octet-stream"),
                AppCallAnswer.Json { IsRefusal: true } refused =>
                    Results.Json(refused.Node, statusCode: StatusCodes.Status422UnprocessableEntity),
                AppCallAnswer.Json json => Results.Json(json.Node),
                _ => throw new InvalidOperationException("A read answers a value, bytes or a refusal.")
            };
        });

    // The credential the agent holds for the apps server it dials, and none where it dials none.
    private static bool FromTheAppsServer(HttpRequest request, McpCredentials credentials, SharedServers shared) =>
        shared.Apps is { } apps
        && ServerAddress.FromUrl(apps) is { } server
        && credentials.For(server) is { } credential
        && SharedSecret.Matches(request.Headers.Authorization.ToString(), credential);
}