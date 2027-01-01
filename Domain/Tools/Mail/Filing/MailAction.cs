namespace Domain.Tools.Mail.Filing;

// The action files of a mailbox's directory: what each takes, and how it says so.
public sealed record MailAction(string Name, string Usage)
{
    public const string MoveName = "move";
    public const string MarkName = "mark";
    public const string NewFolderName = "new_folder";
    public const string UndoName = "undo";

    public const string To = "to";
    public const string Where = "where";
    public const string DryRun = "dry-run";

    // Options that take a value, and those that take none.
    public IReadOnlyList<string> Valued { get; private init; } = [];
    public IReadOnlyList<string> Switches { get; private init; } = [];

    public static IReadOnlyList<MailAction> All(int mostMessages, TimeSpan kept) =>
    [
        new(MoveName, $"""
            ./move --to <folder> (<key>... | --where <condition>) [--dry-run]
            Puts messages in a mail folder, named by its path under folders/: ./move --to "Facturas/2026" --where "from_domain = 'iberdrola.es'"
            {Which(mostMessages)}
            """) { Valued = [To, Where], Switches = [DryRun] },
        new(MarkName, $"""
            ./mark (--read | --unread | --flag | --unflag) (<key>... | --where <condition>) [--dry-run]
            Changes one mark of messages: ./mark --read --where "folder = 'Inbox' and received < now() - interval 30 day"
            {Which(mostMessages)}
            """) { Valued = [Where], Switches = [.. MailMark.All.Select(mark => mark.Name), DryRun] },
        new(NewFolderName, """
            ./new_folder <path>
            Makes a mail folder, and those above it that are missing: ./new_folder "Facturas/2026". A `/` inside a name is %2F.
            One that is there is renamed or put in another by moving its directory, and thrown away with all it holds by removing it.
            """),
        new(UndoName, $"""
            ./undo <operation>...
            Puts back what an operation changed, by the id it answered: ./undo o3f9x
            Those before it are in operations/, newest first, for {kept.TotalDays:0} days. Several are put back together. What somebody changed
            since is left as it is, and so is a new folder that holds something. An undo is an operation too, and can be undone.
            """)
    ];

    private static string Which(int mostMessages) => $"""
        <key> is a message's own (~k3f9) or its path. <condition> is what would follow WHERE in a query on `messages`; what is in
        deleted items, junk and drafts is left out unless it names `folder`.
        --dry-run answers how many and shows a few, and changes nothing. One run changes {mostMessages} at most, the newest, and says
        how many are left: run it again for those.
        """;
}

// One mark a message has or has not.
public sealed record MailMark(string Name, DTOs.Mail.MailAspect Of, bool IsSet)
{
    public static IReadOnlyList<MailMark> All { get; } =
    [
        new("read", DTOs.Mail.MailAspect.Read, IsSet: true), new("unread", DTOs.Mail.MailAspect.Read, IsSet: false),
        new("flag", DTOs.Mail.MailAspect.Flagged, IsSet: true), new("unflag", DTOs.Mail.MailAspect.Flagged, IsSet: false)
    ];
}

// The words one run of an action was given.
public sealed record MailActionWords(IReadOnlyDictionary<string, string> Values, IReadOnlySet<string> Switches, IReadOnlyList<string> Rest)
{
    // `--name value` and `--name=value`, in any order among the rest. Problem says what of it the action does not take.
    public static (MailActionWords Words, string? Problem) Read(MailAction action, IReadOnlyList<string> words)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var switches = new HashSet<string>(StringComparer.Ordinal);
        var rest = new List<string>();
        string? problem = null;
        for (var i = 0; i < words.Count && problem is null; i++)
        {
            if (!words[i].StartsWith("--", StringComparison.Ordinal))
            {
                rest.Add(words[i]);
                continue;
            }

            var (name, given) = words[i][2..].Split('=', 2) is [var before, var after] ? (before, after) : (words[i][2..], null);
            if (action.Switches.Contains(name) && given is null)
            {
                switches.Add(name);
            }
            else if (!action.Valued.Contains(name))
            {
                problem = $"./{action.Name} takes no --{name}{(given is null ? "" : "=")}.";
            }
            else if (values.ContainsKey(name))
            {
                problem = $"--{name} is given twice.";
            }
            else if ((given ?? (i + 1 < words.Count ? words[++i] : null)) is { Length: > 0 } value)
            {
                values[name] = value;
            }
            else
            {
                problem = $"--{name} needs a value.";
            }
        }

        return (new MailActionWords(values, switches, rest), problem);
    }
}