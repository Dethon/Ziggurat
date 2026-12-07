using Microsoft.JSInterop;
using WebChat.Client.Contracts;

namespace WebChat.Client.Services;

public sealed class LastVisitStorage(IJSRuntime js, ILogger<LastVisitStorage> logger) : ILastVisitStorage
{
    public async ValueTask<string?> ReadAsync(string key)
    {
        try
        {
            return await js.InvokeAsync<string?>("lastVisit.read", key);
        }
        catch (JSException refused)
        {
            logger.LogDebug(refused, "Nothing read of the last visit");
            return null;
        }
    }

    public async ValueTask WriteAsync(string key, string json)
    {
        try
        {
            await js.InvokeVoidAsync("lastVisit.write", key, json);
        }
        catch (JSException refused)
        {
            logger.LogDebug(refused, "Nothing kept of this visit");
        }
    }

    public async ValueTask KeepScreenOfAsync(string slug)
    {
        try
        {
            await js.InvokeVoidAsync("lastVisit.keepScreenOf", slug);
        }
        catch (JSException refused)
        {
            logger.LogDebug(refused, "The screen will not be kept");
        }
    }

    public async ValueTask HandOverAsync()
    {
        try
        {
            await js.InvokeVoidAsync("lastVisit.handOver");
        }
        catch (JSException refused)
        {
            logger.LogDebug(refused, "The painted screen was not handed over");
        }
    }

    public async ValueTask ClearAsync()
    {
        try
        {
            await js.InvokeVoidAsync("lastVisit.clear");
        }
        catch (JSException refused)
        {
            logger.LogDebug(refused, "The last visit could not be cleared");
        }
    }
}