using Domain.DTOs.Channel;
using Domain.Extensions;
using Domain.Prompts;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents;

// The system prompt an agent's turn is given, as itself or as a built app.
internal sealed class AgentInstructions(
    AgentSpec spec, IReadOnlyList<PromptSection> domainPrompts, TimeProvider timeProvider, ILogger? logger)
{
    private string? _reportedWarnings;

    // The household's zone, which its day and its bare times are read in. One this host does not know
    // reads as the host's rather than failing the turn: accounts checked the name against a zone list
    // of its own when it was saved.
    public TimeZoneInfo Zone => TimeZones.Named(spec.TimeZone) ?? timeProvider.LocalTimeZone;

    // Every section this agent has, handed to the composer as data. Nothing about the order lives
    // here any more: a section carries its own band, and what used to be a chain of Prepend and
    // Append calls with a comment each is now the manifest those comments moved into.
    public string ForPersona(ThreadSession session) =>
        Compose(common => common with
        {
            Description = spec.Description,
            Selected = spec.PromptSections,
            Domain = domainPrompts,
            FileSystem = session.FileSystemPrompts,
            Client = session.ClientManager.Prompts,
            Skills = session.Skills,
            CustomInstructions = spec.CustomInstructions
        });

    // A built app's ask is answered by the app's instructions in place of the persona, around what every
    // agent carries: the mounts, prompts and skills of the servers it declared, and the agent's day, zone
    // and language, as for any turn.
    public string ForApp(AppTurn app, ThreadSession? session) =>
        Compose(common => common with
        {
            FileSystem = session?.FileSystemPrompts ?? [],
            Client = session?.ClientManager.Prompts ?? [],
            Skills = session?.Skills ?? [],
            AppInstructions = app.Instructions
        });

    // What every prompt of this agent carries whatever it is built from — who it is, its language, and its
    // household's day and zone — shaped into a persona's prompt or an app's.
    private string Compose(Func<PromptContext, PromptContext> shape)
    {
        var zone = Zone;
        var assembly = PromptComposer.Compose(shape(new PromptContext
        {
            AgentId = spec.AgentId,
            Name = spec.PromptName,
            Language = spec.Language,
            Now = TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), zone),
            // Named only where it is not the host's own: the home's agents read the prompt they always
            // read, and a household elsewhere is told whose eight o'clock it is.
            TimeZone = zone.Id == timeProvider.LocalTimeZone.Id ? null : zone.Id
        }));

        ReportPromptWarnings(assembly);

        return assembly.Text;
    }

    // Reported once per distinct set, because instructions are rebuilt for every turn: a server
    // whose prompt grew past its budget would otherwise say so on every turn of every conversation
    // for as long as it stayed that way. The budget tests are what fail a build over it; this is
    // what tells a running deployment which section changed under it.
    private void ReportPromptWarnings(PromptAssembly assembly)
    {
        if (assembly.Warnings.Count == 0)
        {
            return;
        }

        var reported = string.Join("; ", assembly.Warnings);
        if (Interlocked.Exchange(ref _reportedWarnings, reported) == reported)
        {
            return;
        }

        logger?.LogWarning(
            "Agent '{AgentName}' assembled a system prompt of {Tokens} tokens with {Count} manifest " +
            "warning(s): {Warnings}",
            spec.DisplayName, assembly.TokenCount, assembly.Warnings.Count, reported);
    }
}