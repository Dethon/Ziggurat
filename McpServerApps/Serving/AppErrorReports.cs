using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Domain.Metrics;
using Infrastructure.Metrics;
using McpServerApps.Calls;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Serving;

// A runtime error a page of the app reports (POST /_errors): the page's word for what went wrong, held to
// AppErrorReport's shape; the server's for everything else, stamped with who reported it, on which origin, from which
// browser and when, and kept on that app alone.
//
// - The author's own report keeps the page's text. Another member's keeps only what the server checks
//   against what the origin serves (AppErrorReduction), since its page could write what it read about
//   that member into any word of the report and the author reads this file.
// - A person's report is also a household error the operator sees (an ErrorEvent under the app's own
//   household, on the deployment's metrics feed): its app's label and kind, and the author's own message
//   or a member's error type (an ask's, a write's, a notification's or the settings' code), never a stack nor a member's text.
// - A check's page reports too, and is answered as kept, but nothing is: its report.json already shows the
//   agent those page errors, every viewport of every check is a new page whose reports would push people's
//   out of the newest Errors:Kept, and no person met them.
// - At most Errors:PerSessionPerMinute reports a session a minute: one broken loop is one session, and
//   past it a report is answered 429 and kept nowhere until the minute is out. The client library holds
//   itself well under that, and reads no more of an answer than its status.
public sealed class AppErrorReports(AppErrorLog log, AppsSettings settings, TimeProvider clock, IMetricsPublisher? metrics = null)
    : IPageCallKind
{
    public const string ServiceName = "mcp-apps";

    private readonly IMetricsPublisher _metrics = metrics ?? NoOpMetricsPublisher.Instance;

    private const int MaxUserAgent = 500;

    private static readonly OriginAnswer _kept = OriginAnswer.Empty(StatusCodes.Status204NoContent);

    private readonly SessionMinutes _minutes = new(
        clock, settings.Errors.PerSessionPerMinute, OriginAnswer.Empty(StatusCodes.Status429TooManyRequests));

    IReadOnlyList<PageCall> IPageCallKind.Calls =>
    [
        new()
        {
            Path = AppErrors.OriginPath,
            Kind = null,
            MaxBytes = 16 * 1024,
            Shape = body => (AppErrorReport.Parse(body) as AppErrorReportParse.Valid)?.Report,
            Malformed = OriginAnswer.Empty(StatusCodes.Status400BadRequest),
            Unchecked = (AppViewers.Unchecked, OriginAnswer.Empty(StatusCodes.Status503ServiceUnavailable)),
            Rate = _minutes,
            Answer = ReportAsync,
            Unheard = _kept,
            Bare = true
        }
    ];

    private async Task<OriginAnswer> ReportAsync(PageRequest asked, CancellationToken ct)
    {
        var (report, app, session, request) = ((AppErrorReport)asked.Said!, asked.App, asked.Session, asked.Http);
        var userAgent = request.Headers.UserAgent.ToString();
        var label = $"{app.Slug}-{app.Id}{(session.Origin.Preview ? AppOrigin.PreviewSuffix : "")}";
        var entry = new AppErrorEntry
        {
            Time = clock.GetUtcNow(),
            Kind = report.Kind,
            Message = report.Message,
            Stack = report.Stack,
            Route = report.Route,
            UserAgent = userAgent.Length > MaxUserAgent ? userAgent[..MaxUserAgent] : userAgent,
            Viewer = session.Person.UserId,
            Origin = session.Origin.Preview ? AppErrorEntry.Preview : AppErrorEntry.Published,
            Read = report.Read,
            Write = report.Write,
            Ask = report.Ask,
            Notify = report.Notify,
            Settings = report.Settings
        };
        if (session.Person != app.Author)
        {
            entry = await ReducedAsync(entry, report, request.Host.Value ?? "", asked.Served, ct);
        }

        await log.RecordAsync(app, entry, ct);
        _metrics.ForHousehold(app.HouseholdId).Publish(new ErrorEvent
        {
            Service = ServiceName,
            ErrorType = AppErrors.ErrorType,
            Message = $"{label}: {report.Kind}: {entry.Message ?? entry.Name ?? entry.Read?.Envelope.ErrorCode ?? entry.Ask?.Envelope.ErrorCode ?? entry.Write?.Envelope.ErrorCode ?? entry.Notify?.Envelope.ErrorCode ?? entry.Settings?.Envelope.ErrorCode}"
        });

        return _kept;
    }

    // Another member's report, kept as no more than the server checks against what the origin serves
    // (AppErrorReduction): their page's text never reaches the author, who reads this file.
    private static async Task<AppErrorEntry> ReducedAsync(
        AppErrorEntry entry, AppErrorReport report, string authority, ServedFiles served, CancellationToken ct)
    {
        // The first places on the origin, each path looked up once (a stack is the page's to make long) and
        // kept in the origin's own spelling.
        var places = AppErrorReduction.Places(report.Stack, authority).Take(AppErrorReduction.MaxFrames).ToList();
        var files = (await Task.WhenAll(places.Select(p => p.Path).Distinct(StringComparer.Ordinal)
                .Select(async path => (Path: path, Served: await served.ServedPathAsync(path, directories: false, ct)))))
            .Where(p => p.Served is not null).ToDictionary(p => p.Path, p => p.Served!, StringComparer.Ordinal);
        var frames = places.Where(p => files.ContainsKey(p.Path)).Select(p => (p with { Path = files[p.Path] }).ToString()).ToList();

        return entry with
        {
            Name = report is { Read: null, Ask: null, Write: null, Notify: null, Settings: null } ? AppErrorReduction.NameOf(report.Message) : null,
            Message = null,
            Stack = null,
            Frames = frames,
            Route = await served.ServedPathAsync(report.Route, directories: true, ct),
            UserAgent = null,
            Read = report.Read is { } read
                ? new AppErrorRead
                {
                    Operation = read.Operation,
                    Path = AppErrorReduction.MountOf(read.Path, served.Manifest.Reads),
                    Envelope = new AppErrorEnvelope { ErrorCode = read.Envelope.ErrorCode }
                }
                : null,
            Write = report.Write is { } write ? AppErrorReduction.Write(write, served.Manifest.Writes) : null,
            Ask = report.Ask is { } ask ? new AppErrorAsk { Envelope = new AppErrorEnvelope { ErrorCode = ask.Envelope.ErrorCode } } : null,
            Notify = report.Notify is { } notify
                ? new AppErrorNotify { Envelope = new AppErrorEnvelope { ErrorCode = notify.Envelope.ErrorCode } }
                : null,
            Settings = report.Settings is { } picked
                ? new AppErrorPicked { Envelope = new AppErrorEnvelope { ErrorCode = picked.Envelope.ErrorCode } }
                : null,
            Reduced = AppErrorReduction.Note
        };
    }
}