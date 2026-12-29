using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Skills;
using Domain.Tools.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Documents;
using Infrastructure.Clients.Video;
using Infrastructure.Judgments;
using Infrastructure.Tunnels;
using JetBrains.Annotations;

namespace Agent.Settings;

public record AgentSettings
{
    public required OpenRouterConfiguration OpenRouter { get; init; }
    public required RedisConfiguration Redis { get; init; }

    // Where a household's ChatGPT plan is spent, and how long a plan at its limit is left alone.
    public ChatGptPlanOptions ChatGptPlan { get; init; } = new();

    // No agents: a household's are its configuration's, kept by the accounts service
    // (.claude/rules/household-config.md), read per turn and built from the shipped templates or the
    // definitions seeded for it (HouseholdAgents).

    // Who answers when the channel that carried a message named no agent, for a channel whose messages
    // belong to one agent by nature; any other channel's go to the household's default. Empty is legal
    // and means every such message reaches its household's default.
    public AgentDefaults AgentDefaults { get; [UsedImplicitly] init; } = new();
    public ChannelEndpoint[] ChannelEndpoints { get; init; } = [];

    // The deployment's worker profiles, every household's agents' alike: a worker runs its parent's
    // model for its parent's household, and the household's `workers` feature decides whether its
    // agents may spawn one at all.
    public SubAgentDefinition[] SubAgents { get; init; } = [];

    // Where the deployment runs each shared server, by the household feature that offers it.
    public SharedServers SharedServers { get; init; } = new();
    public PatchableModel[] PatchableModels { get; init; } = [];
    public AttachmentConfiguration Attachments { get; init; } = new();
    public ReadImageConfiguration ReadImages { get; init; } = new();
    public VideoReadSettings VideoReading { get; init; } = new();

    public AudioReadSettings AudioReading { get; init; } = new();

    public SoundListeningSettings SoundListening { get; init; } = new();

    public DocumentReadSettings DocumentReading { get; init; } = new();
    public RetentionSettings Retention { get; init; } = new();
    public AgentApiConfiguration AgentApi { get; init; } = new();

    // Where the accounts service publishes the keys its assertions verify with (ACCOUNTS__JWKSURL):
    // the registration API takes its person from the one SexyTime forwards.
    public AccountsClientConfig Accounts { get; init; } = new();

    // Each configured MCP server's own credential, keyed by the name it answers to (ServerAddress.Name,
    // the host the agent dials it at — MCP__SECRETS__<host>): every configured endpoint and channel
    // connection presents the one for its server, the same value that server binds as its own
    // (MCP__SHAREDSECRET).
    public McpGateSettings Mcp { get; init; } = new();

    // The key the agent signs its call tokens with, and the delegations deferred turns act on. A deployment names a directory in the agent's own volume (SIGNING__KEYDIRECTORY), where the
    // key is generated on first start; a test stack hands it a fixed one (SIGNING__PRIVATEKEY).
    public SigningKeySettings Signing { get; init; } = new();

    public CallTokenSettings CallTokens { get; init; } = new();

    // How long a login handoff's delegation lives; a schedule's or a watch's lives as long as the
    // object it names.
    public DelegationSettings Delegations { get; init; } = new();

    // Where a fire whose author named no channel is delivered (Domain/delivery.json), which the agent
    // reads too: a fire acting for somebody must deliver where that default says, not wherever the
    // server that raised it chose.
    public DeliverySettings Delivery { get; init; } = new();

    // The browser origins the registration API answers with credentials (CORS__ALLOWEDORIGINS__n),
    // the same section the hub binds.
    public CorsSettings Cors { get; init; } = new();
    public LemonadeChatConfiguration LemonadeChat { get; init; } = new();
    public TypeSafeOptions TypeSafe { get; init; } = new();
    public SkillPreloadSettings SkillPreload { get; init; } = new();
    public ExecScreenSettings ExecScreen { get; init; } = new();
    public VfsBridgeSettings VfsBridge { get; init; } = new();

    // How long a built app's viewer registry is kept with nobody calling through it.
    public AppCallSettings AppCalls { get; init; } = new();
}

// The Lemonade chat host: somebody's own box on the local network, outside the compose stack, and
// possibly off. Its address is the one per-deployment value, and empty means the feature does not
// exist. The key is a secret and optional — a box that checks none needs none.
public record LemonadeChatConfiguration
{
    public string ApiUrl { get; [UsedImplicitly] init; } = "";
    public string? ApiKey { get; [UsedImplicitly] init; }

    // How long any box, the deployment's or a household's, may go without saying anything: before its
    // first word, which is where a local model spends minutes, and between any two after it.
    public TimeSpan AnswerTimeout { get; [UsedImplicitly] init; } = LemonadeChatClient.DefaultAnswerWithin;
}

// The custom-agent registration API's gate. A secret, so it arrives as an environment variable
// and nowhere else; empty refuses every call, because a deployment that forgot to set it must not
// be one anyone reaching the public proxy can register agents on.
public record AgentApiConfiguration
{
    public string SharedSecret { get; [UsedImplicitly] init; } = "";
}

public record AttachmentConfiguration
{
    // The most pictures one request carries: past it the oldest leave view, down to half (MediaInView).
    // These four are for a model whose vendor is not in ByVendor, which any of dozens of hosts may
    // answer: under the strictest seen, so a long conversation never fails its turns on them.
    public int MaxPicturesPerRequest { get; [UsedImplicitly] init; } = MediaLimits.Default.Pictures;

    // And the most of their bytes: a request is uploaded whole on every tool round, and the strictest
    // hosts refuse one over 30 MB, which 20 MB of pictures stays under once base64 makes it 28.
    public long MaxPictureBytesPerRequest { get; [UsedImplicitly] init; } = MediaLimits.Default.PictureBytes;

    // And the most of those bytes that are clips of videos the model read: a long video read a stretch
    // at a time adds one every round.
    public long MaxReadClipBytesPerRequest { get; [UsedImplicitly] init; } = MediaLimits.Default.ReadClipBytes;

    // And the most pages of PDFs the model read. The model's own window bounds them too, per send.
    public int MaxReadDocumentPagesPerRequest { get; [UsedImplicitly] init; } = MediaLimits.Default.ReadDocumentPages;

    // What a vendor's own models take instead, by the vendor's part of a model's id.
    public IReadOnlyDictionary<string, VendorAttachmentConfiguration> ByVendor { get; [UsedImplicitly] init; } =
        new Dictionary<string, VendorAttachmentConfiguration>();

    // And what a model asked on a household's ChatGPT plan takes, over a socket that uploads each picture once.
    public VendorAttachmentConfiguration? OnChatGptPlan { get; [UsedImplicitly] init; }

    public MediaLimits Limits
    {
        get
        {
            var common = new MediaLimits
            {
                Pictures = MaxPicturesPerRequest,
                PictureBytes = MaxPictureBytesPerRequest,
                ReadClipBytes = MaxReadClipBytesPerRequest,
                ReadDocumentPages = MaxReadDocumentPagesPerRequest
            };
            return common with
            {
                ByVendor = ByVendor.ToDictionary(vendor => vendor.Key, vendor => vendor.Value.Over(common)),
                OnChatGptPlan = OnChatGptPlan?.Over(common)
            };
        }
    }
}

// One vendor's own limits, each the common one where it is left out.
public record VendorAttachmentConfiguration
{
    public int? MaxPicturesPerRequest { get; [UsedImplicitly] init; }
    public long? MaxPictureBytesPerRequest { get; [UsedImplicitly] init; }
    public long? MaxReadClipBytesPerRequest { get; [UsedImplicitly] init; }
    public int? MaxReadDocumentPagesPerRequest { get; [UsedImplicitly] init; }

    // The largest single picture the vendor takes, where it is under what a read or an upload may be:
    // it refuses the whole request over a larger one (MediaLimits.OnePictureBytes).
    public long? MaxOnePictureBytes { get; [UsedImplicitly] init; }

    // And the longest side it takes once a conversation has had more than so many (MediaLimits.EdgeAmongMany).
    public int? ManyPictures { get; [UsedImplicitly] init; }
    public int? MaxEdgeAmongMany { get; [UsedImplicitly] init; }

    public MediaLimits Over(MediaLimits common) => new()
    {
        Pictures = MaxPicturesPerRequest ?? common.Pictures,
        PictureBytes = MaxPictureBytesPerRequest ?? common.PictureBytes,
        ReadClipBytes = MaxReadClipBytesPerRequest ?? common.ReadClipBytes,
        ReadDocumentPages = MaxReadDocumentPagesPerRequest ?? common.ReadDocumentPages,
        OnePictureBytes = MaxOnePictureBytes ?? common.OnePictureBytes,
        ManyPictures = ManyPictures ?? common.ManyPictures,
        EdgeAmongMany = MaxEdgeAmongMany ?? common.EdgeAmongMany
    };
}

// A single-host tunable, so it lives here alone: no compose entry and no shared policy file, because
// nothing outside this process has to agree about how large an image the agent will look at.
public record ReadImageConfiguration
{
    // How large one image the model reads may be before it is refused rather than shown. Images are
    // never downscaled or re-encoded — re-encoding would silently change what the model is looking
    // at — so the only thing this bounds is whether one turn carries the file at all.
    public long MaxInlineBytes { get; [UsedImplicitly] init; } = ReadImageSupport.DefaultMaxBytes;
}

public record OpenRouterConfiguration
{
    public required string ApiUrl { get; [UsedImplicitly] init; }
    public required string ApiKey { get; [UsedImplicitly] init; }
    public int? MaxContextTokens { get; [UsedImplicitly] init; }

    // The size, in the model's tokens, at which a turn at work is asked for its conversation's summary
    // and carries on from that, whatever its effort; a model with a size of its own
    // (PatchableModels) goes by that. Unset, only /compact writes one and a turn is cut at its window.
    public int? CompactAtTokens { get; [UsedImplicitly] init; }

    // How long a hosted model may go without saying anything, before its first word or after: every one, on a
    // household's ChatGPT plan or through OpenRouter, for a turn or for memory.
    public TimeSpan AnswerTimeout { get; [UsedImplicitly] init; } = OpenRouterChatClient.DefaultAnswerWithin;

    // And the one asked for that summary: it thinks the whole conversation over first, and past this the turn
    // goes on without one.
    public TimeSpan SummaryAnswerTimeout { get; [UsedImplicitly] init; } = ConversationSummaries.DefaultAnswerWithin;
    public ProviderRouting? ProviderRouting { get; [UsedImplicitly] init; }
}

public record RedisConfiguration
{
    public required string ConnectionString { get; [UsedImplicitly] init; }
}

public record ChannelEndpoint
{
    public required string ChannelId { get; init; }
    public required string Endpoint { get; init; }

    // Attach-only channels (e.g. voice) cannot own a conversation; delivery fan-out
    // orders them last so a topic-owning channel anchors the shared conversation id.
    public bool AttachOnly { get; init; }

    // The review host: a channel that shows another channel's conversation when the message asks
    // for a review copy (ADR 0046). One per deployment; with none, a review copy is simply not made.
    public bool HostsReviewCopies { get; init; }

    // False for a channel that never shows the model's reasoning (voice), so none is sent to it.
    public bool ShowsReasoning { get; init; } = true;

    // True for a channel that is sent a reply's tool calls. Off by default, unlike reasoning: a server
    // that does not know those kinds of reply refuses them.
    public bool ShowsToolCalls { get; init; }

    // Whether a channel that shows calls is sent their answers as well; left out, it is.
    public bool? ShowsToolResults { get; init; }
}