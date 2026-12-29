using System.Collections.ObjectModel;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.State.Topics;

public sealed record TopicsState
{
    public TopicPaging Paging { get; init; } = TopicPaging.Empty;

    public IReadOnlyList<StoredTopic> Topics => Paging.Topics;
    public string? SelectedTopicId { get; init; }

    // The model of the open conversation, picked up when it was selected and held after its row
    // leaves the loaded pages — catch-up collapses the list to a first page, and restoring the
    // open session needs the agent, chat and thread this copy still carries.
    public StoredTopic? SelectedTopic { get; init; }
    // The selection is the last visit's, set without being opened: no session was started for it and
    // its history is the device's copy. The first list the hub answers opens it properly (OpenTopicEffect).
    public bool SelectionRestored { get; init; }

    // The open conversation was a new one until its first words or a file made this topic of it: the same
    // conversation, where any other selection is another one (OpenConversation).
    public bool SelectionBegun { get; init; }

    // A conversation asked for and not begun: nothing of it exists until its first message or file,
    // which is what starts and saves one (NewConversation), so it is no topic, only
    // the open place the list and the header show one in. Opening another conversation, or another
    // agent, leaves nothing behind.
    public bool NewConversationOpen { get; init; }

    public const string NewConversationName = "New conversation";

    // The side chats of each main chat this page was told of, the last written to first, by the main chat's id. They
    // are in no list of topics, the archive and a search among them.
    public IReadOnlyDictionary<string, IReadOnlyList<StoredTopic>> SideChats { get; init; } =
        ReadOnlyDictionary<string, IReadOnlyList<StoredTopic>>.Empty;

    // The side chat opened beside each main chat and not closed since, by the main chat's id.
    public IReadOnlyDictionary<string, string> OpenedBeside { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    public IReadOnlyList<StoredTopic> SideChatsOf(string? topicId) =>
        topicId is null ? [] : SideChats.GetValueOrDefault(topicId, []);

    // The one on screen, which is its main chat's: it is away while another conversation is open.
    public StoredTopic? OpenSideChat =>
        SelectedTopicId is { } main && OpenedBeside.GetValueOrDefault(main) is { } side
            ? SideChatsOf(main).FirstOrDefault(t => t.TopicId == side)
            : null;

    // The open conversation and the side chat beside it are both read, caught up and written in: whatever asks whether
    // a topic is being looked at asks here, and only what is the open conversation's alone asks for SelectedTopicId.
    public bool IsOnScreen(string? topicId) =>
        topicId is not null && (topicId == SelectedTopicId || topicId == OpenSideChat?.TopicId);

    public IReadOnlyList<string> OnScreen =>
        [.. new[] { SelectedTopicId, OpenSideChat?.TopicId }.OfType<string>()];

    public IReadOnlyList<AgentCatalogEntry> Agents { get; init; } = [];
    public string? SelectedAgentId { get; init; }
    // Which list is being read, the ordinary one or the archive. Where a topic is archived by its age
    // only the server knows — see ADR 0024 and `Archived` in CONTEXT.md.
    public bool ShowingArchived { get; init; }

    // What the list is currently a search for, or empty for the ordinary list. Held here rather
    // than in the sidebar because it decides which call every page fetch makes.
    public string SearchQuery { get; init; } = "";

    // Whose topics the list shows (TopicViewer.Lists): everything the person sees until the filter is
    // settled for them (TopicFilterEffect) — their own by default for someone who sees all.
    public TopicFilter Filter { get; init; } = TopicFilter.Everyone;

    // Whose topics someone who sees all may narrow the list to; nobody for anyone else.
    public IReadOnlyList<HouseholdMemberName> People { get; init; } = [];

    // Who is reading the list, once the accounts service has said: what Lists holds a row to.
    public TopicViewer? Viewer { get; init; }

    // Whether the list shows this topic: what the person sees, narrowed by the filter. Every row is
    // held to it, however it arrives — the hub's news, a topic this page started, a rename or a share
    // it made — so a row the filter leaves out never sits in the list or counts on its badge. Until the
    // person is known, the server's own answer is the only rule.
    public bool Lists(StoredTopic topic) => Viewer is null || Viewer.Lists(topic.ToMetadata(), Filter);

    // A topic this page knows: its row, or the open one, whose row may be in another list than the one
    // being read — archived, filtered out, or left behind by a search — or a side chat, which has none. An
    // open conversation is worked in whichever list is beside it, so whatever acts on a topic by its id asks
    // here and never Topics.
    public StoredTopic? Find(string? topicId) =>
        Topics.FirstOrDefault(t => t.TopicId == topicId)
        ?? (SelectedTopic?.TopicId == topicId ? SelectedTopic : null)
        ?? SideChats.Values.SelectMany(sides => sides).FirstOrDefault(t => t.TopicId == topicId);

    private bool IsSearch => !string.IsNullOrWhiteSpace(SearchQuery);

    // The list a person keeps in their own order: neither the archive nor a search.
    public bool IsOrdinary => !ShowingArchived && !IsSearch;

    // Whether the list being read cannot hold this topic, whatever a page asked for earlier says: the
    // person's filter leaves it out, or somebody archived it out of the ordinary list.
    public bool Excludes(StoredTopic topic) =>
        !Lists(topic) || topic.ArchivedByHand && IsOrdinary;

    // Whether news of a topic has a row in the list being read. A search is of every list, but its rows
    // are what it found, so news only changes one it holds. The archive takes a topic archived by hand;
    // one it was listed for its age stays until it is written to or, if a hand archived it, taken back.
    public bool Shows(StoredTopic topic)
    {
        var held = Topics.FirstOrDefault(t => t.TopicId == topic.TopicId);
        return !Excludes(topic) && (IsSearch, ShowingArchived) switch
        {
            (true, _) => held is not null,
            (_, true) => topic.ArchivedByHand || held is { ArchivedByHand: false } && held.LastWriteAt == topic.LastWriteAt,
            _ => true
        };
    }

    // What left the list for good, so a page asked for before does not bring it back (TopicRemovals).
    public TopicRemovals Removals { get; init; } = TopicRemovals.None;

    // The agent this page was on when the household removed it, named until the person picks another
    // or opens a conversation: its conversations went with it, and what they write now goes elsewhere.
    public string? RemovedAgentName { get; init; }

    // True from the start: a page that has not been answered yet has no list, which is not an
    // empty one, and "No conversations yet" on every launch was a claim the first page then took back.
    public bool IsLoading { get; init; } = true;

    public static TopicsState Initial => new();
}