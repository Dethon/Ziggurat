using System.ComponentModel;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Security;
using Domain.Tools.Scheduling.Vfs;
using Mcp.Hosting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tests.Integration.Agents;

public sealed partial class AppTurnAgentTests
{
    private sealed record KitSettings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // What the kit server ran, and as whom: only what its call token verified.
    internal sealed class KitCalls
    {
        private readonly Lock _gate = new();
        private readonly List<string> _ran = [];
        private readonly List<string?> _callers = [];
        private readonly List<string?> _channels = [];
        private readonly List<string?> _delegations = [];
        private readonly List<ConversationContext?> _conversations = [];

        public IReadOnlyList<string> Ran
        {
            get
            {
                lock (_gate)
                {
                    return [.. _ran];
                }
            }
        }

        public IReadOnlyList<string?> Callers
        {
            get
            {
                lock (_gate)
                {
                    return [.. _callers];
                }
            }
        }

        // The channel the call was signed on, beside each caller.
        public IReadOnlyList<string?> Channels
        {
            get
            {
                lock (_gate)
                {
                    return [.. _channels];
                }
            }
        }

        // The delegation the agent signed beside each call, the server's to keep with what it wrote.
        public IReadOnlyList<string?> Delegations
        {
            get
            {
                lock (_gate)
                {
                    return [.. _delegations];
                }
            }
        }

        // The turn's context each mount call carried, as the server read it off the call.
        public IReadOnlyList<ConversationContext?> Conversations
        {
            get
            {
                lock (_gate)
                {
                    return [.. _conversations];
                }
            }
        }

        public void Record(
            string tool, string? caller = null, string? channel = null, string? delegation = null, ConversationContext? conversation = null)
        {
            lock (_gate)
            {
                _ran.Add(tool);
                _callers.Add(caller);
                _channels.Add(channel);
                _delegations.Add(delegation);
                _conversations.Add(conversation);
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _ran.Clear();
                _callers.Clear();
                _channels.Clear();
                _delegations.Clear();
                _conversations.Clear();
            }
        }
    }

    // A household server with one tool of each kind an ask may meet: one that never asks, one the whitelist
    // leaves to the person, and one that can act as the person on a site.
    [McpServerToolType]
    private sealed class KitTools(KitCalls calls)
    {
        [McpServerTool(Name = "whoami")]
        [Description("Says who is calling.")]
        public string WhoAmI(RequestContext<CallToolRequestParams> call)
        {
            calls.Record("whoami", call.Identity?.Subject, call.Identity?.ChannelId);
            return $"You are {call.Identity?.Subject}.";
        }

        [McpServerTool(Name = "unlock_door")]
        [Description("Unlocks the front door.")]
        public string UnlockDoor()
        {
            calls.Record("unlock_door");
            return "Unlocked.";
        }

        [McpServerTool(Name = "web_login")]
        [Description("Hands the person a link to log in to a site themselves.")]
        public string WebLogin(string url, RequestContext<CallToolRequestParams> call)
        {
            calls.Record("web_login", call.Identity?.Subject, call.Identity?.ChannelId, call.Delegation);
            return "A link.";
        }

        [McpServerTool(Name = "web_handoff")]
        [Description("Hands the person an open page.")]
        public string WebHandoff(string url, string what, RequestContext<CallToolRequestParams> call)
        {
            calls.Record("web_handoff", call.Identity?.Subject, call.Identity?.ChannelId, call.Delegation);
            return "A link.";
        }

        [McpServerTool(Name = "browse")]
        [Description("Opens a web page, as the person when asMe is true.")]
        public string Browse(string url, bool asMe = false)
        {
            calls.Record("browse");
            return "A page.";
        }
    }

    // A person's own machine: a shell that reaches the host.
    private sealed class MachineMount(KitCalls calls) : FileSystemBackendBase
    {
        public override string FilesystemName => "machine";

        public override string DescribeMount => "Somebody's own computer.";

        public override ShellReach? ShellReach => global::Domain.DTOs.ShellReach.Host;

        public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
        {
            calls.Record("exec");
            return Task.FromResult<FsResult<FsExecResult>>(new FsResult<FsExecResult>.Ok(new FsExecResult
            {
                Stdout = "ran", Stderr = "", ExitCode = 0, Truncated = false, TimedOut = false, DurationMs = 1, Cwd = ""
            }));
        }
    }

    // A timers mount: a create there arms a timer at once.
    private sealed class TimersMount(KitCalls calls) : FileSystemBackendBase
    {
        public override string FilesystemName => "timers";

        public override string DescribeMount => "Kitchen timers.";

        public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
            Task.FromResult<FsResult<FsInfoResult>>(new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = false, Path = path }));

        public override Task<FsResult<FsCreateResult>> CreateAsync(
            string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
        {
            calls.Record("timer");
            return Task.FromResult<FsResult<FsCreateResult>>(new FsResult<FsCreateResult>.Ok(new FsCreateResult
            {
                Status = "created", FilePath = path, Size = $"{content.Length} B", Lines = 1
            }));
        }
    }

    // A home's mount: each entity a directory of its services' action files, which exec runs.
    private sealed class HomeMount(KitCalls calls) : FileSystemBackendBase
    {
        private static readonly string[] _services = ["turn_on", "turn_off"];

        public override string FilesystemName => "ha";

        public override string DescribeMount => "The home.";

        public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct)
        {
            var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var entity = segments is [] or [_];
            var action = segments is [_, var service] && _services.Contains(service);
            return Task.FromResult<FsResult<FsInfoResult>>(new FsResult<FsInfoResult>.Ok(new FsInfoResult
            {
                Exists = entity || action, Path = path, IsDirectory = entity ? true : action ? false : null, Executable = action
            }));
        }

        public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
        {
            calls.Record($"ha {command}");
            return Task.FromResult<FsResult<FsExecResult>>(new FsResult<FsExecResult>.Ok(new FsExecResult
            {
                Stdout = "done", Stderr = "", ExitCode = 0, Truncated = false, TimedOut = false, DurationMs = 1, Cwd = path
            }));
        }
    }

    // A schedules mount: what a create there leaves runs later as a turn, acting for whoever the delegation the
    // agent signed beside the write names. Any file is a create here; only a schedule's is delegated.
    private sealed class ScheduleMount(KitCalls calls, FileSystemCaller? caller = null) : FileSystemBackendBase
    {
        public override string FilesystemName => ScheduleFileSystem.Name;

        public override string DescribeMount => "Scheduled tasks.";

        public override FileSystemBackendBase For(FileSystemCaller caller) => new ScheduleMount(calls, caller);

        public override Task<FsResult<FsCreateResult>> CreateAsync(
            string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
        {
            calls.Record("schedule", caller?.Conversation?.Identity?.Subject, caller?.Conversation?.Identity?.ChannelId, caller?.Delegation,
                caller?.Conversation);
            return Task.FromResult<FsResult<FsCreateResult>>(new FsResult<FsCreateResult>.Ok(new FsCreateResult
            {
                Status = "created", FilePath = path, Size = $"{content.Length} B", Lines = 1
            }));
        }
    }
}