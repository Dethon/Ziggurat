using Accounts.Links;
using Accounts.Mailboxes;
using Accounts.Members;
using Accounts.Passkeys;
using Accounts.Sessions;
using Accounts.Store;
using Domain.DTOs.WebChat;
using Domain.Extensions;

namespace Accounts.Pages;

// A name or picture that was refused, and why, for the form to show again as it was typed.
internal sealed record RefusedProfile(string DisplayName, string AvatarUrl, string Problem);

// What the account page draws: laid out as the household's admin pages are, a line for each thing that says how it
// stands, opened in place for what there is to do with it. The native disclosure element is the opening, so a page
// whose script has not run still opens.
internal sealed record AccountPageView
{
    public const string LastPasskey =
        "It is your only passkey, so it stays: add another before revoking this one, or you could not sign in again.";

    public required Member Me { get; init; }
    public required string? AvatarUrl { get; init; }
    public required string Household { get; init; }
    public required IReadOnlyList<Passkey> Passkeys { get; init; }
    public required IReadOnlyList<SignedInDevice> Devices { get; init; }
    public required string ThisSession { get; init; }
    public required bool TelegramLinked { get; init; }

    // Null where the deployment offers none to link.
    public required IReadOnlyList<Mailbox>? Mailboxes { get; init; }
    public required bool HasVoice { get; init; }
    public required IReadOnlyList<string> SeesAll { get; init; }
    public required IReadOnlyList<string> ReadsSugaryLogs { get; init; }

    // Where Back leads, and the query every form carries it on by.
    public required string Back { get; init; }
    public required string Query { get; init; }

    // The antiforgery token, as a form's hidden field and for the script to send.
    public required string FormField { get; init; }
    public required string RequestToken { get; init; }

    public required TimeZoneInfo Zone { get; init; }
    public required DateTimeOffset Now { get; init; }

    public TelegramCode? Code { get; init; }
    public string? CodeLink { get; init; }
    public RefusedProfile? Refused { get; init; }

    private string Here => Encode(Query);

    private string? ThisPasskey => Devices.FirstOrDefault(d => d.Id == ThisSession)?.PasskeyId;

    public string Render() =>
        $"""
         <header class="bar">
           <div class="bar-title">{SpaceIcon.Svg(null)}Your account</div>
           <nav>
             {(Me.Role == Role.Owner ? $"<a href=\"{MembersPage.AdminArea}\">Household</a>" : "")}
             <a class="back" data-back href="{Encode(Back)}">{AccountsPages.Icon(AccountsPages.Icons.Back, 16)}Back</a>
           </nav>
         </header>
         <main class="page">
           {(Me.UsesWebChat ? "" : $"<p class=\"notice warning\" role=\"status\" data-no-webchat>{SessionCheck.NoWebChatNotice}</p>")}
           <div class="who">
             {Face()}
             <div>
               <h1>{Encode(Me.DisplayName)}</h1>
               <p>{(Me.Role == Role.Owner ? "An owner" : "A member")} of {Encode(Household)}{(Me.IsOperator ? ", and the deployment's operator" : "")}.</p>
             </div>
             <form method="post" action="{AccountsApp.PathBase}{AccountPage.SignOutPath}{Here}">{FormField}<button type="submit">{AccountsPages.Icon(AccountsPages.Icons.SignOut)}Sign out</button></form>
           </div>
           <div class="rows">
             {NameAndPicture()}
             {Telegram()}
             {MailboxesRow()}
             {Voice()}
           </div>
           {PasskeyRows()}
           {DeviceRows()}
           <section class="group" aria-labelledby="readers">
             <h2 id="readers">Who can read what is yours</h2>
             <div class="rows">
               {Readers("sees-all", "Conversations", "These people can read every conversation in the household, yours included.", SeesAll)}
               {Readers("reads-sugary-logs", "Sugary log", "These people can read everyone's log, yours included, in the Sugary app and through their agent.", ReadsSugaryLogs)}
             </div>
           </section>
           <p id="saved" class="saved" role="status">{AccountsPages.Icon(AccountsPages.Icons.Check)}Saved</p>
         </main>
         """;

    // The initials stand under the picture, and are what is seen when it does not load.
    private string Face()
    {
        var picture = AvatarUrl is null ? "" : $"<img src=\"{Encode(AvatarUrl)}\" alt=\"\">";
        return $"""<span class="face" aria-hidden="true" style="background:{AvatarHelper.GetColorForUser(Me.DisplayName)}">{Encode(AvatarHelper.GetInitials(Me.DisplayName))}{picture}</span>""";
    }

    private string NameAndPicture() => Opening("profile", "Name and picture", "What the household sees beside what you write.",
        $"""
         <form method="post" action="{AccountPage.Url}/profile{Here}">{FormField}
           {(Refused is null ? "" : $"<p class=\"status error\" role=\"alert\">{Encode(Refused.Problem)}</p>")}
           <div class="field">
             <label for="display-name">Name</label>
             <input id="display-name" name="displayName" required maxlength="{Accounts.People.Profile.DisplayNameLength}" value="{Encode(Refused?.DisplayName ?? Me.DisplayName)}" autocomplete="nickname">
           </div>
           <div class="field">
             <label for="avatar-url">Picture</label>
             <input id="avatar-url" name="avatarUrl" maxlength="{Accounts.People.Profile.AvatarUrlLength}" value="{Encode(Refused?.AvatarUrl ?? AvatarUrl ?? "")}" aria-describedby="avatar-hint" inputmode="url" autocapitalize="off" autocorrect="off" spellcheck="false">
             <p id="avatar-hint" class="hint">A web address (https://…), or a path on this site (/avatars/…). Empty, your initials stand for you.</p>
           </div>
           <div class="actions"><button type="submit" class="primary">Save</button></div>
         </form>
         """,
        open: Refused is not null);

    private string Telegram()
    {
        var ask = $"""
                   <form method="post" action="{AccountPage.Url}/telegram{Here}#telegram">{FormField}
                     <div class="actions"><button type="submit">Get a Telegram link</button></div>
                   </form>
                   """;
        return Opening("telegram", "Telegram", "Talk to the household's agents from Telegram, as yourself.",
            $"""
             <p>{(TelegramLinked
                 ? "The bot knows you. To move to another Telegram, get a link and open it there."
                 : "Get a link and open it on the phone with your Telegram, so the bot knows you.")}</p>
             {(Code is null ? ask : Minted(Code))}
             """,
            trail: TelegramLinked ? "<span class=\"pill\">Linked</span>" : "<span class=\"pill none\">Not linked</span>",
            open: Code is not null);
    }

    private string Minted(TelegramCode code)
    {
        var until = $"It works once, until {WrittenTime.Of(code.ExpiresAt, Zone)}.";
        return CodeLink is null
            ? $"""
               <div class="minted">
                 <p>Send the deployment's bot <code>/start</code> followed by this code. {until}</p>
                 {Copied($"<code data-telegram-code>{code.Code}</code>")}
               </div>
               """
            : $"""
               <div class="minted">
                 <p>On the phone with your Telegram, open this and press Start. {until}</p>
                 {Copied($"<code>{Encode(CodeLink)}</code>")}
                 <div class="actions"><a class="button primary" data-telegram-link href="{Encode(CodeLink)}">Open Telegram</a></div>
               </div>
               """;
    }

    private string MailboxesRow()
    {
        if (Mailboxes is null)
        {
            return "";
        }

        var (state, pill, link, button) = Mailboxes switch
        {
            [] => ("Not linked", "pill none", "Continue with Microsoft", "button primary"),
            _ when Mailboxes.Any(m => m.SignIn is null) => ("Link again", "pill failing", "Link again", "button primary"),
            _ when Mailboxes.Any(m => m.FailingSince is not null) => ("Not answering", "pill failing", "Link another", "button"),
            _ => ("Linked", "pill", "Link another", "button")
        };
        return Opening("mailboxes", "Mailboxes",
            Mailboxes.Count == 0
                ? "Have your agents read, sort and answer your Outlook mail."
                : string.Join(", ", Mailboxes.Select(m => Encode(m.Address))),
            $"""
             {string.Concat(Mailboxes.Select(MailboxLine))}
             <p>You sign in at Microsoft and allow it there. Agents open your mailbox only for you, never for anybody else in
             the household, and ask you before every message they send. What they tell you of it stays in your conversations,
             for whoever can read those.</p>
             <div class="actions"><a class="{button}" href="{MailboxPages.StartUrl}{Here}">{link}</a></div>
             """,
            trail: $"<span class=\"{pill}\">{state}</span>");
    }

    private string MailboxLine(Mailbox mailbox)
    {
        var address = Encode(mailbox.Address);
        var how = mailbox switch
        {
            { FailingSince: { } since, SignIn: null } => $"Microsoft ended the sign-in, noticed {Ago(since)}: link it again below.",
            { FailingSince: { } since } => $"It stopped answering {Ago(since)}, and is tried again by itself.",
            _ => $"Last worked {Ago(mailbox.LastWorkedAt)}."
        };
        return $"""
                <form method="post" action="{MailboxPages.UnlinkUrl(mailbox.Id)}{Here}" data-mailbox-id="{mailbox.Id}">{FormField}
                  <p><strong>{address}</strong><br>{how}</p>
                  <div class="actions"><button type="button" class="danger" data-ask aria-label="Unlink {address}">Unlink</button></div>
                  <div class="question" data-question tabindex="-1" hidden>
                    <strong>Unlink {address}?</strong>
                    <p>Your agents stop opening it, and what was kept of it here is deleted. Nothing changes in the mailbox. To
                    take the permission back at Microsoft too, remove the app on <a href="{OutlookClient.AppsPage}">your Microsoft account</a>.</p>
                    <div class="actions"><button type="button" data-keep>Keep it</button><button type="submit" class="danger">Unlink</button></div>
                  </div>
                </form>
                """;
    }

    private string Voice() => HasVoice
        ? Opening("voice", "Voice", "Teach the household's satellites who is speaking.",
            $"""
             <p>So that the household's voice satellites know your voice, run this on one of them and follow what it asks:</p>
             {Copied($"<code>scripts/enroll-voice.sh {Me.Id}</code>")}
             """)
        : """
          <div class="row"><span class="row-text">
            <span class="row-name">Voice</span>
            <span class="row-meta">The household has no voice satellites: once an owner sets up its voice server, this is where you learn how to enroll your voice.</span>
          </span></div>
          """;

    private string PasskeyRows() =>
        $"""
         <section class="group" aria-labelledby="passkeys" data-passkey="add" data-antiforgery="{Encode(RequestToken)}">
           <div class="group-heading">
             <div>
               <h2 id="passkeys">Passkeys</h2>
               <p class="hint">Each lives on the device, or the phone account, that made it.</p>
             </div>
             <button type="button" id="go">{AccountsPages.Icon(AccountsPages.Icons.Key)}Add a passkey</button>
           </div>
           <p id="status" class="status" role="status"></p>
           {(Passkeys.Count == 0 ? "<p class=\"empty\">None yet: add one, or this device is the only way in while it stays signed in.</p>" : $"<ul class=\"rows\">{string.Concat(Passkeys.Select(PasskeyRow))}</ul>")}
         </section>
         """;

    private string PasskeyRow(Passkey passkey)
    {
        var signedIn = Devices.Where(d => d.PasskeyId == passkey.Id).ToList();
        var badge = passkey.Id == ThisPasskey ? Badge("signed in this device") : "";
        var name = $"Added {WrittenTime.Of(passkey.CreatedAt, Zone)}";
        var used = passkey.LastUsedAt is { } at ? $"Last used {Ago(at)}" : "Not used yet";
        var meta = signedIn.Count == 0
            ? used
            : $"{used}, on {string.Join(", ", signedIn.Select(d => Encode(DeviceNames.Of(d.Device))).Distinct())}";
        var row = Passkeys.Count == 1
            ? Line(name, $"{meta}</span><span class=\"row-meta\">{LastPasskey}", badge)
            : Opening($"passkey-{passkey.Id}", name, meta, Revoking(passkey, signedIn), badge: badge);
        return $"""<li data-passkey-id="{passkey.Id}">{row}</li>""";
    }

    private string Revoking(Passkey passkey, IReadOnlyList<SignedInDevice> signedIn)
    {
        var signedOut = signedIn.Count == 0
            ? "<p>It signs nobody in again.</p>"
            : $"""
               <p>It signs nobody in again, and what it signed in is signed out:</p>
               <ul>{string.Concat(signedIn.Select(d => $"<li>{Encode(DeviceNames.Of(d.Device))}{(d.Id == ThisSession ? ", which signs you out here" : "")}</li>"))}</ul>
               """;
        return $"""
                <form method="post" action="{AccountPage.Url}/passkeys/{passkey.Id}/revoke{Here}">{FormField}
                  <button type="button" class="danger" data-ask>Revoke passkey</button>
                  <div class="question" data-question tabindex="-1" hidden>
                    <strong>Revoke this passkey?</strong>
                    {signedOut}
                    <div class="actions"><button type="button" data-keep>Keep it</button><button type="submit" class="danger">Revoke passkey</button></div>
                  </div>
                </form>
                """;
    }

    private string DeviceRows() =>
        $"""
         <section class="group" aria-labelledby="devices">
           <h2 id="devices">Signed-in devices</h2>
           <ul class="rows">{string.Concat(Devices.OrderByDescending(d => d.Id == ThisSession).Select(DeviceRow))}</ul>
         </section>
         """;

    private string DeviceRow(SignedInDevice device)
    {
        var name = Encode(DeviceNames.Of(device.Device));
        var here = device.Id == ThisSession;
        var signOut = here
            ? ""
            : $"""<form method="post" action="{AccountPage.Url}/sessions/{device.Id}/revoke{Here}">{FormField}<button type="submit" class="small" aria-label="Sign out {name}">Sign out</button></form>""";
        return $"""
                <li class="row" data-session-id="{device.Id}">
                  <span class="row-text">
                    <span class="row-title"><span class="row-name" title="{Encode(device.Device ?? "")}">{name}</span>{(here ? Badge("this device") : "")}</span>
                    <span class="row-meta">Signed in {Ago(device.CreatedAt)}{(here ? "" : $", last seen {Ago(device.LastSeenAt)}")}</span>
                  </span>
                  {signOut}
                </li>
                """;
    }

    private static string Readers(string id, string name, string who, IReadOnlyList<string> readers) =>
        $"""
         <section class="row setting" aria-label="{name}" data-{id}>
           <span class="row-text"><span class="row-name">{name}</span><span class="row-meta">{who}</span></span>
           <span class="row-value">{(readers.Count == 0 ? "Nobody" : string.Join(", ", readers.Select(Encode)))}</span>
         </section>
         """;

    // One line that opens. What is passed is markup already, all of it but the name's own words phrasing content.
    private static string Opening(
        string id, string name, string meta, string body, string trail = "", string badge = "", bool open = false) =>
        $"""
         <details id="{id}"{(open ? " open" : "")}>
           <summary class="row">{Text(name, meta, badge)}{trail}{AccountsPages.Icon(AccountsPages.Icons.Opens, cssClass: "chevron")}</summary>
           <div class="row-body">{body}</div>
         </details>
         """;

    private static string Line(string name, string meta, string badge) =>
        $"""<div class="row">{Text(name, meta, badge)}</div>""";

    private static string Text(string name, string meta, string badge) =>
        $"""<span class="row-text"><span class="row-title"><span class="row-name">{name}</span>{badge}</span><span class="row-meta">{meta}</span></span>""";

    private static string Badge(string text) =>
        $"""<span class="badge{(text == "this device" ? " this-device" : "")}">{text}</span>""";

    // Something to hand on whole, and the button that copies it: nobody selects forty characters on a phone.
    private static string Copied(string value) =>
        $"""<div class="copy"><span class="copy-value">{value}</span><button type="button" data-copy>{AccountsPages.Icon(AccountsPages.Icons.Copy, 16)}Copy</button></div>""";

    private string Ago(DateTimeOffset at) =>
        $"""<time title="{WrittenTime.Of(at, Zone)}">{WrittenTime.Ago(at, Now, Zone)}</time>""";

    private static string Encode(string text) => AccountsPages.Encode(text);
}