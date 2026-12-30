using Domain.DTOs;

namespace Domain.Apps;

// Which built app a request is for, read from its Host alone: the one label under the apps domain is
// `<slug>-<id>` for the published app, `<slug>-<id>-preview-<name>` for the working files of the
// conversation so named (WorkingCopyName) and `<slug>-<id>-preview` for the shared ones. Only the id and
// the name decide — the slug is checked for shape and otherwise ignored — so a renamed app's old links
// still open it. Anything else under or beside the domain is no app.
public sealed record AppOrigin(string Id, bool Preview, string? Copy = null)
{
    private const string PreviewSuffix = "-preview";

    public static AppOrigin Published(string id) => new(id, Preview: false);

    public static AppOrigin PreviewOf(string id, string? copy) => new(id, Preview: true, copy);

    public static AppOrigin? Parse(string host, string appsDomain)
    {
        var name = WithoutPort(host).TrimEnd('.').ToLowerInvariant();
        var suffix = "." + appsDomain.TrimEnd('.').ToLowerInvariant();
        if (!name.EndsWith(suffix, StringComparison.Ordinal))
        {
            return null;
        }

        var label = name[..^suffix.Length];
        var last = label[(label.LastIndexOf('-') + 1)..];
        var copy = WorkingCopyName.IsValid(last) && label.EndsWith($"{PreviewSuffix}-{last}", StringComparison.Ordinal) ? last : null;
        var unnamed = copy is null ? label : label[..^(copy.Length + 1)];
        var preview = unnamed.EndsWith(PreviewSuffix, StringComparison.Ordinal);
        var app = preview ? unnamed[..^PreviewSuffix.Length] : unnamed;
        var dash = app.LastIndexOf('-');
        return dash > 0 && Slugs.IsValid(app[..dash]) && BuiltAppId.IsValid(app[(dash + 1)..])
            ? new AppOrigin(app[(dash + 1)..], preview, copy)
            : null;
    }

    // The one label it is under the apps domain, for an app of that slug.
    public string Label(string slug) => $"{slug}-{Id}{(Preview ? PreviewSuffix : "")}{(Copy is null ? "" : $"-{Copy}")}";

    public string HostOf(string slug, string appsDomain) => $"{Label(slug)}.{appsDomain}";

    private static string WithoutPort(string host)
    {
        var colon = host.LastIndexOf(':');
        return colon >= 0 && host[(colon + 1)..].All(char.IsAsciiDigit) ? host[..colon] : host;
    }
}