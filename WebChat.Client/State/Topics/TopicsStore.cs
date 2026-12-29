using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using WebChat.Client.Models;
using WebChat.Client.State.Space;
using WebChat.Client.State.UserIdentity;
using WebChat.Client.State.Visits;

namespace WebChat.Client.State.Topics;

// The first page of a list being started over: a first load, an agent change, or catch-up after
// an interruption. Everything held is replaced, cursor included.
public record TopicsLoaded(IReadOnlyList<StoredTopic> Topics, string? NextCursor = null) : IAction;

// The command: fetch the page below the cursor. Ignored while one is already in flight or the
// range has ended.
public record LoadMoreTopics : IAction;

public record TopicsPageAppended(IReadOnlyList<StoredTopic> Topics, string? NextCursor) : IAction;

// The command: show the archived range instead of the ordinary one, or the other way back.
// Archived is where a topic sits in the index, so this changes which range is read and nothing
// about any topic.
public record ShowArchivedTopics(bool Archived) : IAction;

// The list read again from the top under this filter: a different list, as the archive is, not a
// filter over the rows held. The person's pick is ChooseTopicFilter, which is also remembered.
public record FilterTopics(TopicFilter Filter) : IAction;

// The person picked whose topics to list (TopicFilterEffect remembers it and lists them).
public record ChooseTopicFilter(TopicFilter Filter) : IAction;

public record HouseholdPeopleLoaded(IReadOnlyList<HouseholdMemberName> People) : IAction;

// The command: ask the server for conversations matching this. An empty query is the ordinary
// list again — searching is a different range to read, not a filter over the rows already held,
// which past the first page could only ever find what the client happened to have.
public record SearchTopics(string Query) : IAction;

// The command: something was written to a conversation in this space, so read again the topics last
// written to. What comes back is merged in rather than replacing what is held: the rows keep their
// places and the pages someone has scrolled through, and a topic no page has reached is held for its badge.
public record RefreshTopicList : IAction;

// Begun: the topic just made of the new conversation on screen, by its first words or a file.
// SideChatId: the side chat to open with it, once the hub has said what side chats it has.
public record SelectTopic(string? TopicId, bool Begun = false, string? SideChatId = null) : IAction;

// The command: open a side chat beside a conversation. words: what it is asked at once. quote: what waits unsent in its
// composer. typed: what stood in the main chat's composer, whose files go along; it is put back there if none was opened.
public record StartSideChat(string TopicId, string? Words = null, string? Quote = null, string? Typed = null) : IAction;

// All the side chats a conversation has.
public record SideChatsLoaded(string TopicId, IReadOnlyList<StoredTopic> SideChats) : IAction;

// By the main chat's id.
public record OpenSideChat(string TopicId, string SideChatId) : IAction;

public record CloseSideChat(string TopicId) : IAction;

public record AddTopic(StoredTopic Topic) : IAction;

public record UpdateTopic(StoredTopic Topic) : IAction;

// The command: ask for a rename. The row keeps its old name until the server took the new one,
// for the same reason a deleted row stays until the delete was made.
public record RenameTopic(string TopicId, string Name) : IAction;

// The command: share a topic with the household, or stop. The row says so once the server took it.
public record ShareTopic(string TopicId, bool Shared) : IAction;

// The command: put a topic straight after another in the person's own order, or at the head of the list.
public record MoveTopic(string TopicId, string? AfterTopicId) : IAction;

// The command: archive a topic before its age would, or take it back. The row moves on the hub's news.
public record ArchiveTopic(string TopicId, bool Archived) : IAction;

// The command: ask for a delete. The row itself only leaves on TopicRemoved, once the
// server confirmed — so a delete that could not be made never touches the sidebar.
public record RemoveTopic(string TopicId, string? AgentId = null, long? ChatId = null, long? ThreadId = null) : IAction;

public record TopicRemoved(string TopicId) : IAction;

public record SetAgents(IReadOnlyList<AgentCatalogEntry> Agents) : IAction;

// The hub said agents may have changed; what they are is asked of it again (InitializationEffect).
public record AgentsUpdated : IAction;

// Picked is false when the client chose for the person (a space opening on its own agent), which is
// then not remembered as their pick.
public record SelectAgent(string AgentId, bool Picked = true) : IAction;

// The hub said the household's people changed (OnAccessChanged): the connection is renewed, then the
// list read again (AccessChangedEffect).
public record AccessChanged : IAction;

public record CreateNewTopic : IAction;

public record Initialize : IAction;

public sealed class TopicsStore : IDisposable
{
    private readonly Store<TopicsState> _store;

    public TopicsStore(Dispatcher dispatcher)
    {
        _store = new Store<TopicsState>(TopicsState.Initial);

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public TopicsState State => _store.State;

    public IObservable<TopicsState> StateObservable => _store.StateObservable;

    public void Dispose() => _store.Dispose();

    private static TopicsState Restored(TopicsState state, LastVisitRestored restored)
    {
        var visit = restored.Visit;
        var topics = visit.Topics.Select(StoredTopic.FromMetadata).ToList();
        var open = topics.FirstOrDefault(t => t.TopicId == visit.OpenTopicId);
        return state with
        {
            Viewer = state.Viewer ?? visit.Person.Viewer,
            Agents = visit.Agents,
            SelectedAgentId = visit.SelectedAgentId,
            Filter = visit.Filter,
            Paging = TopicPaging.FirstPage(topics, null),
            IsLoading = false,
            SelectedTopicId = open?.TopicId,
            SelectedTopic = open,
            SelectionRestored = open is not null
        };
    }

    private static TopicsState Reduce(TopicsState state, IAction action) => action switch
    {
        TopicsLoaded a => state with
        {
            Paging = TopicPaging.FirstPage(a.Topics, a.NextCursor, state.IsOrdinary),
            IsLoading = false
        },

        TopicsPageAppended a => state with
        {
            Paging = state.Paging.AppendPage(a.Topics, a.NextCursor),
            IsLoading = false
        },

        // The model is picked up here, while the row is still loaded, and kept even when a later
        // first page replaces the list without it — the open session's identity must not depend
        // on which page its row happens to sit on.
        SelectTopic a => state with
        {
            SelectionRestored = false,
            SelectionBegun = a.Begun,
            SelectedTopicId = a.TopicId,
            NewConversationOpen = a.TopicId is null && state.NewConversationOpen,
            RemovedAgentName = a.TopicId is null ? state.RemovedAgentName : null,
            SelectedTopic = a.TopicId is null
                ? null
                : state.Find(a.TopicId)
        },

        // The rows held belong to the range that was being read, so switching range starts the
        // list over rather than mixing the two.
        ShowArchivedTopics a => state with
        {
            ShowingArchived = a.Archived,
            Paging = TopicPaging.Empty,
            IsLoading = true
        },

        FilterTopics a => state with
        {
            Filter = a.Filter,
            Paging = TopicPaging.Empty,
            IsLoading = true
        },

        HouseholdPeopleLoaded a => state with { People = a.People },

        SearchTopics a => state with
        {
            SearchQuery = a.Query,
            Paging = TopicPaging.Empty,
            IsLoading = true
        },

        // A side chat is kept under its main chat, whatever the list being read.
        AddTopic { Topic.SideOf: { } beside } a => WithSideChat(state, beside.TopicId, a.Topic),

        UpdateTopic { Topic.SideOf: { } beside } a =>
            WithSideChat(state, beside.TopicId, KeepingAStandInName(state, a.Topic)),

        SideChatsLoaded a => state with
        {
            SideChats = state.SideChats.With(
                a.TopicId, LastWrittenFirst(a.SideChats.Select(side => KeepingAStandInName(state, side))))
        },

        OpenSideChat a => state with { OpenedBeside = state.OpenedBeside.With(a.TopicId, a.SideChatId) },

        CloseSideChat a when state.OpenedBeside.ContainsKey(a.TopicId) =>
            state with { OpenedBeside = state.OpenedBeside.Without(a.TopicId) },

        AddTopic a => state with
        {
            Paging = state.Lists(a.Topic) ? state.Paging.Insert(a.Topic) : state.Paging
        },

        // A row's mark that its name is still a stand-in is the client's alone, so news of the topic
        // under the same name keeps it: the hub telling every page a topic was read replaced the row
        // and left a conversation started by a file named after the file for good.
        // A row the list no longer shows is let go, and nothing else: the person still sees the
        // topic, so one open on screen stays open, as it was last told.
        UpdateTopic a => Updated(state, KeepingAStandInName(state, a.Topic)),

        SignedIn a => state with { Viewer = a.Person.Viewer },

        // Only onto a page the hub has told nothing: an answer of its own is never replaced by a memory.
        LastVisitRestored a when state.Agents.Count == 0 => Restored(state, a),

        TopicRemoved a => state with
        {
            SideChats = state.SideChats
                .Where(held => held.Key != a.TopicId)
                .ToDictionary(held => held.Key, held => (IReadOnlyList<StoredTopic>)[.. held.Value.Where(t => t.TopicId != a.TopicId)]),
            OpenedBeside = state.OpenedBeside
                .Where(opened => opened.Key != a.TopicId && opened.Value != a.TopicId)
                .ToDictionary(),
            Paging = state.Paging.Remove(a.TopicId),
            Removals = state.Removals.With(a.TopicId),
            SelectedTopicId = state.SelectedTopicId == a.TopicId ? null : state.SelectedTopicId,
            SelectedTopic = state.SelectedTopicId == a.TopicId ? null : state.SelectedTopic
        },

        // A live catalog refresh may drop the selected agent; fall back to the first available
        // (or null when empty) so the UI never points at a ghost agent. The selected topic
        // belonged to the dropped agent, so it goes with it, exactly as SelectAgent does —
        // the new agent's topics load right after, and a topic id that survives that load is
        // one every later send fails to find.
        SetAgents a when state.SelectedAgentId is not null && a.Agents.All(ag => ag.Id != state.SelectedAgentId) =>
            state with
            {
                Agents = a.Agents,
                RemovedAgentName = state.Agents.FirstOrDefault(ag => ag.Id == state.SelectedAgentId)?.Name,
                SelectedAgentId = a.Agents.FirstOrDefault()?.Id,
                SelectedTopicId = null,
                SelectedTopic = null,
                NewConversationOpen = false,
                SearchQuery = "",
                ShowingArchived = false
            },

        SetAgents a => state with
        {
            Agents = a.Agents
        },

        // The first load settling on the agent the last visit was already drawn on is no switch, and
        // must not close the conversation that visit left open: by then the hub's list may have
        // opened it. A person's own pick of the agent shown never gets here (the picker skips it).
        SelectAgent a when !a.Picked && a.AgentId == state.SelectedAgentId => state,

        // The query and the archive toggle belonged to the list being read on the previous
        // agent. A switch starts a clean ordinary view: kept, they would caption the new
        // agent's rows as a search or archive and drive the next scroll against that range.
        SelectAgent a => state with
        {
            SelectedAgentId = a.AgentId,
            RemovedAgentName = a.Picked ? null : state.RemovedAgentName,
            SelectedTopicId = null,
            SelectedTopic = null,
            NewConversationOpen = false,
            SearchQuery = "",
            ShowingArchived = false
        },

        // Another space's list is a clean ordinary view for the same reason, on the agent already shown too, and
        // a conversation of the space left is not in it.
        // "+" pressed on a page still loading its first space left none: it is what the person asked last.
        SpaceValidated { Rejoined: false } a => InAnotherSpace(state, a.Slug) with
        {
            NewConversationOpen = state.NewConversationOpen && state.SelectedAgentId is null,
            SearchQuery = "",
            ShowingArchived = false
        },

        CreateNewTopic => state with
        {
            SelectedTopicId = null,
            SelectedTopic = null,
            NewConversationOpen = true
        },

        _ => state
    };

    private static TopicsState WithSideChat(TopicsState state, string mainTopicId, StoredTopic side) => state with
    {
        SideChats = state.SideChats.With(
            mainTopicId,
            LastWrittenFirst([side, .. state.SideChatsOf(mainTopicId).Where(t => t.TopicId != side.TopicId)]))
    };

    private static IReadOnlyList<StoredTopic> LastWrittenFirst(IEnumerable<StoredTopic> topics) =>
        [.. topics.OrderByDescending(t => t.LastWriteAt)];

    private static TopicsState InAnotherSpace(TopicsState state, string slug) =>
        state.SelectedTopic is { } open && open.SpaceSlug != slug
            ? state with { SelectionRestored = false, SelectedTopicId = null, SelectedTopic = null }
            : state;

    private static TopicsState Updated(TopicsState state, StoredTopic topic)
    {
        var paging = state.Shows(topic) ? state.Paging.Upsert(topic) : state.Paging.Remove(topic.TopicId);
        return state with
        {
            Paging = paging,
            Removals = state.Excludes(topic) ? state.Removals.With(topic.TopicId) : state.Removals,

            // The row's copy where there is one: the fresher of the two, which news need not be.
            SelectedTopic = state.SelectedTopicId == topic.TopicId
                ? paging.Topics.FirstOrDefault(t => t.TopicId == topic.TopicId) ?? topic
                : state.SelectedTopic
        };
    }

    private static StoredTopic KeepingAStandInName(TopicsState state, StoredTopic topic)
    {
        if (topic.NameIsAStandIn
            || state.Find(topic.TopicId) is not { NameIsAStandIn: true } held
            || held.Name != topic.Name)
        {
            return topic;
        }

        var kept = StoredTopic.FromMetadata(topic.ToMetadata());
        kept.NameIsAStandIn = true;
        return kept;
    }
}