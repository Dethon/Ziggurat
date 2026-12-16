using Microsoft.JSInterop;
using WebChat.Client.Contracts;

namespace WebChat.Client.Services;

public sealed class PageVisibility(IJSRuntime jsRuntime) : IPageVisibility
{
    public ValueTask<bool> IsHiddenAsync() => jsRuntime.InvokeAsync<bool>("visibilityHelper.isHidden");
}