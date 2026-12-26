using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.Exceptions;
using McpServerSugary.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace McpServerSugary.App;

// The app and the HTTP API it calls, on every route but /mcp. These routes are called by a person's
// phone through the proxy, whose session check names the person in a signed assertion (Person); /mcp is
// the deployment's and keeps its own secret. There is no sign-in here: signing in is the accounts
// service's, once for every app of the deployment.
public static class SugaryApp
{
    public const string AccountsUnavailable = "accounts-unavailable";

    public static IServiceCollection AddSugaryApp(this IServiceCollection services, SugarySettings settings)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.ConfigureHttpJsonOptions(json =>
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

        services.AddHttpClient<OpenFoodFactsClient>(http =>
        {
            http.BaseAddress = new Uri(settings.OpenFoodFactsUrl);
            http.Timeout = TimeSpan.FromSeconds(15);
            // Open Food Facts asks every client to identify itself.
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Sugary", "1.0"));
        });

        return services;
    }

    public static WebApplication MapSugaryApp(this WebApplication app)
    {
        // The built app is the web root's: wwwroot beside the server in the image, filled by the
        // image's node stage (Sugary.Client). The app itself holds nobody's data, so it is served to
        // anyone the proxy lets through; everything a person keeps is under /api.
        var files = new StaticFileOptions { OnPrepareResponse = context => CacheRule(context.Context) };
        app.UseDefaultFiles();
        app.UseStaticFiles(files);

        // The accounts service is asked who may use Sugary, whether a widget's session lives and what day it is
        // at a household's home (SugaryAccess, WidgetAccess, HomeCalendar). Whichever it did not answer, the
        // request is to be tried again: a 503 whose code tells it from the others.
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (AccountsUnansweredException ex) when (!context.Response.HasStarted)
            {
                app.Logger.LogWarning(ex, "The accounts service did not answer for a {Method} request to Sugary", context.Request.Method);
                await Results.Problem("Your household could not be read just now. Try again in a moment.",
                        statusCode: StatusCodes.Status503ServiceUnavailable,
                        extensions: new Dictionary<string, object?> { ["code"] = AccountsUnavailable })
                    .ExecuteAsync(context);
            }
        });

        // Before any route binds its person, so a request naming nobody is told so plainly — a 401,
        // which is what sends the app to sign in — rather than a route's 400 for a missing parameter.
        // The assertion is verified here, once a request, and every route binds the person it named.
        // Then who may use Sugary and whose log the request reads (SugaryAccess), once, for every route.
        app.Use(async (context, next) =>
        {
            // A widget's address: no session check stands in front of it, so its token is held to
            // everything one would have asked. Nothing it answers is for a cache to keep.
            if (context.Request.Path.StartsWithSegments("/widget", out var afterWidget))
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                if (await WidgetAccess.AdmitAsync(context, WidgetAccess.TokenIn(afterWidget), context.RequestAborted) is { } shut)
                {
                    await shut.ExecuteAsync(context);
                    return;
                }
            }

            if (context.Request.Path.StartsWithSegments("/api"))
            {
                if (await Person.SignedInAsync(context, context.RequestAborted) is not { } person)
                {
                    await Results.Problem("Not signed in.", statusCode: StatusCodes.Status401Unauthorized)
                        .ExecuteAsync(context);
                    return;
                }

                if (await SugaryAccess.AdmitAsync(context, person, context.RequestAborted) is { } refused)
                {
                    await refused.ExecuteAsync(context);
                    return;
                }
            }

            await next(context);
        });

        var api = app.MapGroup("/api");
        OneLogWriteAtATime.Apply(api);
        api.MapSessionEndpoints();
        api.MapMealEndpoints();
        api.MapDoseEndpoints();
        api.MapPenEndpoints();
        api.MapProfileEndpoints();
        api.MapPushEndpoints();
        api.MapExerciseEndpoints();
        api.MapBloodReadingEndpoints();
        api.MapPeriodEndpoints();
        api.MapGlucoseEndpoints();
        api.MapDayNoteEndpoints();
        api.MapCycleReminderEndpoints();
        api.MapFoodEndpoints();
        api.MapRecipeEndpoints();
        api.MapProductEndpoints();
        api.MapExportEndpoints();
        api.MapEstimateEndpoints();
        api.MapLabelEndpoints();
        api.MapPantryFoodEndpoints();
        api.MapWidgetTokenEndpoints();

        api.MapFallback(() => Results.NotFound());
        app.MapWidgetEndpoints();
        // Any other path without a file name is one of the app's own screens.
        app.MapFallbackToFile("index.html", files);
        return app;
    }

    // Vite fingerprints everything under assets/; the rest (index.html, the service worker, the
    // manifest) must be revalidated or a phone keeps running an old build.
    private static void CacheRule(HttpContext context) =>
        context.Response.Headers.CacheControl = context.Request.Path.StartsWithSegments("/assets")
            ? "public, max-age=31536000, immutable"
            : "no-cache";
}