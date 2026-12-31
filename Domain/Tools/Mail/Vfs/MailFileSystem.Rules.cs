using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Reading;
using Domain.Tools.Mail.Rules;

namespace Domain.Tools.Mail.Vfs;

// The inbox rules, each a file. Their person is asked about every write and removal, and shown what the rule would do in
// words; the write carries a seal of the rule as it was and as it would be, and none is made without one or as another.
public sealed partial class MailFileSystem
{
    private const string RulesName = MailNames.RulesName;
    private const int MostRuleName = 100;

    [GeneratedRegex(@"\brules\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SaysRules();

    private static bool IsUnderRules(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) is [_, RulesName, ..];

    // Those of a mailbox, in the order they run. `anew`: as they are now, not a moment ago.
    private Task<FsResult<IReadOnlyList<MailNode.Rule>>> RulesOfAsync(IndexedMailbox mailbox, bool anew, CancellationToken ct) =>
        mailbox.Ended
            ? Task.FromResult(SignInEnded<IReadOnlyList<MailNode.Rule>>(mailbox))
            : AskedAsync(mailbox, $"The rules of {MountPoint}/{mailbox.Directory} could not be asked for just now.", async () =>
                await rules.AllAsync(_reader!, mailbox, anew, ct) is { } all
                    ? new FsResult<IReadOnlyList<MailNode.Rule>>.Ok([.. MailNames.Rules(all).Select(rule => new MailNode.Rule(mailbox, rule.File, rule.It))])
                    : HasNoRules<IReadOnlyList<MailNode.Rule>>(mailbox));

    private FsResult<T> HasNoRules<T>(IndexedMailbox mailbox) where T : class => Fail<T>(ToolError.Codes.UnsupportedOperation,
        $"Whoever keeps {MountPoint}/{mailbox.Directory} has no rules, so there are none to read or make.");

    private async Task<FsResult<MailNode>> RuleAtAsync(IndexedMailbox mailbox, string path, string name, CancellationToken ct) =>
        !(await RulesOfAsync(mailbox, anew: false, ct)).TryGetValue(out var all, out var failed) ? new FsResult<MailNode>.Err(failed)
        : RuleNamed(all, name) is { } rule ? Found(rule)
        : NotFound<MailNode>(path);

    private static MailNode.Rule? RuleNamed(IReadOnlyList<MailNode.Rule> rules, string name) =>
        rules.FirstOrDefault(rule => rule.Name.Equals(name.Normalize(), StringComparison.OrdinalIgnoreCase));

    private async Task<string> RuleTextAsync(MailNode.Rule rule, CancellationToken ct) => RuleFile.Write(rule.It, FolderPaths(await TreeAsync(rule.Of, ct)));

    private static Func<string, string?> FolderPaths(MailTree tree)
    {
        var paths = tree.Folders.ToDictionary(place => place.Folder.ProviderId, place => place.Path, StringComparer.Ordinal);
        return paths.GetValueOrDefault;
    }

    private static RuleWords InWords(MailRule rule, MailTree tree)
    {
        var paths = FolderPaths(tree);
        return RuleWords.Of(rule, folder => paths(folder) ?? RuleFile.FolderGone);
    }

    // Asked for only by a statement that names them: they are the provider's to answer, a call for each mailbox.
    private async Task<(IReadOnlyList<RuleRow> Rows, string? Note)> RuleRowsAsync(
        string sql, IReadOnlyList<MailboxContents> contents, CancellationToken ct)
    {
        if (!SaysRules().IsMatch(sql))
        {
            return ([], null);
        }

        var asked = await Task.WhenAll(contents.Select(async at => (at.Tree, Rules: await RulesOfAsync(at.Mailbox, anew: false, ct))));
        return (
            [
                .. asked.SelectMany(at => at.Rules.TryGetValue(out var all, out _)
                    ? all.Select(rule => new RuleRow(rule.Of.Directory, rule.Name, rule.It, InWords(rule.It, at.Tree)))
                    : [])
            ],
            MailStanding.Joined([.. asked.Select(at => at.Rules.TryGetValue(out _, out var failed) ? null : failed.Message)]));
    }

    private async Task<FsResult<FsPreviewResult>> PreviewRuleAsync(AskedCall call, CancellationToken ct) =>
        (await PlannedAsync(call, ct)).Map(plan => new FsPreviewResult
        {
            Path = call.Path, Asks = true, Agrees = plan.Seal, Shows = ShownRule(plan)
        });

    // What a call would make of the rules as they are now, or why it cannot be made.
    private async Task<FsResult<RulePlan>> PlannedAsync(AskedCall call, CancellationToken ct)
    {
        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<RulePlan>.Err(none);
        }

        var segments = call.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (linked.Mailboxes.FirstOrDefault(m => m.Directory.Equals(segments[0], StringComparison.OrdinalIgnoreCase)) is not { } mailbox)
        {
            return NotFound<RulePlan>(call.Path);
        }

        if (call.Operation is not (FileSystemOperations.Create or FileSystemOperations.Edit or FileSystemOperations.Delete))
        {
            return RuleStays<RulePlan>(call.Path);
        }

        if (segments is not [_, _, var file] || !file.EndsWith(MailNames.RuleEnding, StringComparison.OrdinalIgnoreCase))
        {
            return Invalid<RulePlan>($"A rule is a file of its own, {MountPoint}/{mailbox.Directory}/{RulesName}/<a name for it>{MailNames.RuleEnding}: "
                                     + $"'{call.Path}' is none.");
        }

        if (!(await RulesOfAsync(mailbox, anew: true, ct)).TryGetValue(out var all, out var failed))
        {
            return new FsResult<RulePlan>.Err(failed);
        }

        var standing = RuleNamed(all, file);
        if (standing is null && call.Operation != FileSystemOperations.Create)
        {
            return NotFound<RulePlan>(call.Path);
        }

        if (standing is { It.IsReadOnly: true })
        {
            return Fail<RulePlan>(ToolError.Codes.UnsupportedOperation, $"Outlook keeps '{standing.It.Name}' to itself: it can be read here, and not changed.",
                "Its person looks at it in Outlook.");
        }

        var tree = await TreeAsync(mailbox, ct);
        if (call.Operation == FileSystemOperations.Delete)
        {
            return new FsResult<RulePlan>.Ok(new RulePlan(mailbox, tree, standing!.It, null));
        }

        if (standing is not null && call is { Operation: FileSystemOperations.Create, Overwrite: false })
        {
            return Fail<RulePlan>(ToolError.Codes.AlreadyExists, $"There is a rule '{standing.It.Name}' already.",
                "Edit it, write it whole with overwrite, or give the new one another name.");
        }

        var content = call.Content ?? "";
        IReadOnlyList<FsEditDetail> details = [];
        if (call.Operation == FileSystemOperations.Edit)
        {
            if (!TextEdits.Apply(RuleFile.Write(standing!.It, FolderPaths(tree)), call.Edits ?? []).TryGetValue(out var applied, out var unmatched))
            {
                return new FsResult<RulePlan>.Err(unmatched);
            }

            (content, details) = (applied.Text, applied.Details);
        }

        if (!RuleFile.Parse(content, path => FolderNamed(mailbox, tree, path)?.Folder.ProviderId, FoldersOf(tree), standing?.It).TryGetValue(out var what, out var wrong))
        {
            return new FsResult<RulePlan>.Err(wrong);
        }

        var plan = new RulePlan(mailbox, tree, standing?.It, standing is null
            ? new MailRule("", what.Name ?? MailNames.FolderNameOf(file[..^MailNames.RuleEnding.Length]),
                what.Order ?? all.Select(rule => rule.It.Order).DefaultIfEmpty(0).Max() + 1, what.IsOn ?? true)
            {
                When = what.Conditions ?? [], Unless = what.Exceptions ?? [], Do = what.Actions ?? []
            }
            : standing.It with
            {
                Name = what.Name ?? standing.It.Name,
                Order = what.Order ?? standing.It.Order,
                IsOn = what.IsOn ?? standing.It.IsOn,
                // Written whole without them, it has none.
                When = what.Conditions ?? [],
                Unless = what.Exceptions ?? [],
                Do = what.Actions ?? []
            })
        { Applied = details };
        return WhyNoRule(plan) is { } why ? new FsResult<RulePlan>.Err(why) : new FsResult<RulePlan>.Ok(plan);
    }

    private static ToolErrorResult? WhyNoRule(RulePlan plan)
    {
        var (was, will) = (plan.Was, plan.Will!);
        if (was is not null && plan.Before == plan.After)
        {
            return ToolError.Result(ToolError.Codes.InvalidArgument, $"The rule '{was.Name}' is so already: nothing would change.");
        }

        if (will.Name.Length is 0 or > MostRuleName)
        {
            return ToolError.Result(ToolError.Codes.InvalidArgument, $"A rule needs a name, of {MostRuleName} characters at most.");
        }

        // One its person made in Outlook may do what none is let do here. Turned off it does nothing.
        if (was is { IsOn: true } && plan.After == RuleFile.Write(was with { IsOn = false }, plan.FolderOf))
        {
            return null;
        }

        var refused = RuleTerms.Actions.Where(kind => kind.IsRefused && will.Do.Any(term => term.Name == kind.Name)).Select(kind => kind.Name)
            .Concat(will.Unknown).ToList();
        return refused.Count > 0
            ? ToolError.Result(ToolError.Codes.PermissionDenied,
                $"No rule that has {string.Join(" or ", refused)} is written or turned on here.",
                was is null ? "Tell the person: they can make it themselves, in Outlook's settings." : "It can be turned off, with nothing else changed, or removed.")
            : will.Do.Count == 0 ? ToolError.Result(ToolError.Codes.InvalidArgument, "A rule does something: say what in 'do'.", $"As:\n{RuleFile.Example}")
            : null;
    }

    private static CallPreview ShownRule(RulePlan plan)
    {
        var rule = plan.Will ?? plan.Was!;
        var words = InWords(rule, plan.Tree);
        var does = plan switch
        {
            { Will: null } => "Remove this inbox rule?",
            { Was: null } => "Make this inbox rule?",
            { Was.IsOn: true, Will.IsOn: false } => "Turn off this inbox rule?",
            { Was.IsOn: false, Will.IsOn: true } => "Turn on this inbox rule?",
            _ => "Change this inbox rule?"
        };
        return new CallPreview(does,
        [
            .. new (string Name, string? Value)[]
            {
                ("Mailbox", plan.Of.Address),
                ("Rule", MessageText.OneLine(rule.Name)),
                ("When", words.When),
                ("Unless", words.Unless),
                ("Then", words.Does),
                ("Order", rule.Order.ToString(CultureInfo.InvariantCulture)),
                ("On", rule.IsOn ? null : "no, it does nothing until it is turned on"),
                ("Until now", plan is { Was: { } was, Will: { } will } ? Difference(was, will, plan.Tree) : null)
            }.Where(fact => fact.Value is not null).Select(fact => new CallPreviewFact(fact.Name, fact.Value!))
        ]);
    }

    // What else than its being on is another than it was.
    private static string? Difference(MailRule was, MailRule will, MailTree tree)
    {
        var (before, after) = (InWords(was, tree).Sentence, InWords(will, tree).Sentence);
        return string.Join("; ", new[]
        {
            was.Name == will.Name ? null : $"its name was {MessageText.OneLine(was.Name)}",
            was.Order == will.Order ? null : $"its order was {was.Order}",
            before == after ? null : before
        }.OfType<string>()) is { Length: > 0 } said ? said : null;
    }

    // The call planned again as the rules are now, and made if it is still what its person said yes to.
    private async Task<FsResult<KeptRule>> ChangeRuleAsync(AskedCall call, CancellationToken ct)
    {
        if (!(await PlannedAsync(call, ct)).TryGetValue(out var plan, out var refused))
        {
            return new FsResult<KeptRule>.Err(refused);
        }

        var (mailbox, was, will) = (plan.Of, plan.Was, plan.Will);
        var name = (was ?? will!).Name;
        if (_agreed != plan.Seal)
        {
            return _agreed is null
                ? Fail<KeptRule>(ToolError.Codes.PermissionDenied, $"The rule '{name}' was not changed: its person was not asked.",
                    "Write it with the file tools, one call by itself, and they are.")
                : Fail<KeptRule>(ToolError.Codes.UnsupportedOperation,
                    $"The rule '{name}' was not changed: the mailbox's rules were changed after its person was asked, so it is not what they said yes to.",
                    "Read it, and write it again: they are asked again.");
        }

        return await AskedAsync(mailbox,
            $"Outlook could not be reached, and whether the rule '{name}' was changed is not known: list {MountPoint}/{mailbox.Directory}/{RulesName} before writing it again.",
            async () =>
            {
                var answer = was is null ? await rules.MakeAsync(_reader!, mailbox, will!, ct)
                    : will is null ? await rules.RemoveAsync(_reader!, mailbox, was, ct)
                    : await rules.ChangeAsync(_reader!, mailbox, was, will, ct);
                return answer.End switch
                {
                    ChangeEnd.Done => new FsResult<KeptRule>.Ok(await KeptAsync(plan, answer.Rule, ct)),
                    ChangeEnd.Gone => Fail<KeptRule>(ToolError.Codes.NotFound, $"The rule '{name}' is no longer in the mailbox."),
                    ChangeEnd.NotNow => Fail<KeptRule>(ToolError.Codes.TransientDependency, $"Outlook takes no more for now, so the rule '{name}' was not changed."),
                    _ => Fail<KeptRule>(ToolError.Codes.UnsupportedOperation,
                        $"Outlook will not have the rule '{name}' so{(answer.Code is { } code ? $" ({code})" : "")}. Nothing was changed.")
                };
            });
    }

    private async Task<KeptRule> KeptAsync(RulePlan plan, MailRule? now, CancellationToken ct)
    {
        const string arrivingAlone = "It runs on mail as it arrives in the inbox, and not on what is there already.";
        if (now is null)
        {
            return new KeptRule("It is gone, and what it did stays done.", []);
        }

        var file = (await RulesOfAsync(plan.Of, anew: false, ct)).TryGetValue(out var all, out _)
            ? all.FirstOrDefault(rule => rule.It.Id == now.Id)?.Name
            : null;
        return new KeptRule(MailStanding.Joined(
            $"It is {MountPoint}/{plan.Of.Directory}/{RulesName}/{file ?? MailNames.Rules([now])[0].File}.",
            now.IsOn ? arrivingAlone : "It is off, and does nothing until it is turned on.",
            now.IsInError ? "Outlook marks it as in error, and does not run it." : null,
            RuleFile.Write(now with { IsInError = false }, plan.FolderOf) == plan.After ? null : "Outlook has it otherwise than it was written: read it.")!, plan.Applied);
    }

    private FsResult<T> RuleStays<T>(string path) where T : class => Fail<T>(ToolError.Codes.UnsupportedOperation,
        $"'{path}' is a rule of the mailbox, which is neither moved nor copied.",
        "A rule is written with create or edit, where its person is asked about it, and is called otherwise by its 'name'.");

    // The rule as it is and as it would be; null where there is none.
    private sealed record RulePlan(IndexedMailbox Of, MailTree Tree, MailRule? Was, MailRule? Will)
    {
        public IReadOnlyList<FsEditDetail> Applied { get; init; } = [];
        public Func<string, string?> FolderOf { get; } = FolderPaths(Tree);

        public string? Before => Was is null ? null : RuleFile.Write(Was, FolderOf);
        public string? After => Will is null ? null : RuleFile.Write(Will, FolderOf);

        public string Seal => Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join('\0', "rule", Of.Id, Was?.Id, Before, After))));
    }

    private sealed record KeptRule(string Note, IReadOnlyList<FsEditDetail> Applied);
}