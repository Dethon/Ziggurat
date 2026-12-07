using Microsoft.AspNetCore.Components;
using WebChat.Client.Contracts;

namespace WebChat.Client.Services;

public sealed class PageReload(NavigationManager navigation) : IPageReload
{
    public void Reload() => navigation.NavigateTo(navigation.Uri, forceLoad: true);
}