using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatConversationE2ETests;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A long conversation loaded slowly: the hub sent the inside of every folded group with it, 6.4 MB of one
// for the 54 KB its page showed. It is opened on its outline now, and a group's steps are read as it is
// opened.
[Collection(WebChatE2ECollections.ListScroll)]
[Trait("Category", "E2E")]
public class LongConversationE2ETests(WebChatE2EFixture fixture)
{
    private const int Turns = 3;
    private const int Calls = 12;

    // The line of the topic named by its first message, written over: so many turns of so many calls each,
    // every one with a thought, arguments and an answer that say which turn's they are.
    private const string SeedLine =
        """
        for _, key in ipairs(redis.call('KEYS', 'topic@*')) do
            local record = redis.call('GET', key)
            if record and string.find(record, ARGV[1], 1, true) then
                local function field(name) return string.match(record, '"' .. name .. '":"?([^",}]+)') end
                local line = 'agent-key:' .. field('AgentId') .. ':' .. field('ChatId') .. ':' .. field('ThreadId')
                redis.call('DEL', line)
                local n = 0
                local function push(role, contents, id)
                    n = n + 1
                    redis.call('RPUSH', line, '{"Role":"' .. role .. '","Contents":[' .. contents .. '],"MessageId":"' .. id
                        .. '","AdditionalProperties":{"EntryId":"entry' .. n .. '","SenderId":"someone"}}')
                end
                for turn = 1, tonumber(ARGV[2]) do
                    push('user', '{"$type":"text","Text":"' .. ARGV[1] .. ' question ' .. turn .. '"}', 'u' .. turn)
                    for round = 1, tonumber(ARGV[3]) do
                        local call = 'call_' .. turn .. '_' .. round .. '_0123456789abcdef'
                        push('assistant', '{"$type":"reasoning","Text":"Thought ' .. turn .. '.' .. round .. '"},'
                            .. '{"$type":"functionCall","CallId":"' .. call .. '","Name":"domain__filesystem__exec","Arguments":{"path":"/w","command":"echo '
                            .. turn .. '.' .. round .. ' ' .. string.rep('a', 40) .. '"}}', 'a' .. turn .. '_' .. round)
                        push('tool', '{"$type":"functionResult","CallId":"' .. call .. '","Result":{"stdout":"out ' .. turn .. '.' .. round .. ' '
                            .. string.rep('b', 40) .. '","stderr":"","exitCode":0,"durationMs":5}}', 't' .. turn .. '_' .. round)
                    end
                    push('assistant', '{"$type":"text","Text":"' .. ARGV[1] .. ' answer ' .. turn .. '"}', 'w' .. turn)
                end
                return line .. ' ' .. n
            end
        end
        return 'none'
        """;

    // What the hub sent is read off the page's own socket. The first read of a group's steps is refused on it:
    // the group says so and asks again when told to. A connection lost under an opened group has the
    // conversation read again, as an outline, and the group goes on showing what it has, whether or not the
    // rest can be read again.
    [SkippableFact]
    public async Task ALongConversation_OpensWithoutItsGroupsInsides_AndAnOpenedGroupReadsItsOwn_AndKeepsItAcrossACutConnection()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var topic = $"Long{Guid.NewGuid().ToString("N")[..4]}";

        await StandingPage.RunAsync(fixture, async page =>
        {
            var hub = await HubWire.OnAsync(page);
            await SendAsync(page, $"{topic}. Reply with one word. Do not call any tools.");
            await WaitForTurnKeptAsync(page, UserMessage(page, topic));
            (await fixture.RedisAsync("EVAL", SeedLine, "0", topic, $"{Turns}", $"{Calls}")).ShouldStartWith("agent-key:");

            hub.Forget();
            hub.RefusesSteps = true;
            await ReloadWebChatAsync(page);
            await OpenTopicPastTheOverlayAsync(page, topic);

            var groups = page.Locator("#app .turn-activity");
            await Assertions.Expect(page.Locator("#app .chat-message.assistant").Last).ToContainTextAsync($"{topic} answer {Turns}");
            await Assertions.Expect(groups.Locator(".activity-title")).ToHaveTextAsync(Enumerable.Repeat($"Used {Calls} tools", Turns));
            hub.Heard().ShouldContain($"{topic} answer 2");
            hub.Heard().ShouldNotContain("out 2.");
            hub.Heard().ShouldNotContain("echo 2.");
            hub.Heard().ShouldNotContain("Thought 2.");

            var group = groups.Nth(1);
            await group.Locator(".activity-header").ClickAsync();
            await Assertions.Expect(group.Locator(".activity-unread")).ToContainTextAsync("could not be loaded");
            await Assertions.Expect(group.Locator(".activity-step")).ToHaveCountAsync(0);

            hub.RefusesSteps = false;
            await group.GetByText("Try again").ClickAsync();
            await Assertions.Expect(group.Locator(".activity-step")).ToHaveCountAsync(Calls * 2);
            await Assertions.Expect(group.Locator(".activity-unread")).ToHaveCountAsync(0);
            await Assertions.Expect(group.Locator(".reasoning-text").First).ToHaveTextAsync("Thought 2.1");
            var call = group.Locator(".tool-call").First;
            await Assertions.Expect(call.Locator(".tool-call-summary")).ToContainTextAsync("echo 2.1 ");
            await call.Locator(".tool-call-header").ClickAsync();
            await Assertions.Expect(call.Locator(".terminal-out")).ToContainTextAsync("out 2.1 ");
            hub.Heard().ShouldNotContain("out 1.");
            hub.Heard().ShouldNotContain("out 3.");

            await page.EvaluateAsync(
                """
                () => {
                    const group = document.querySelectorAll('#app .turn-activity')[1];
                    window.emptied = false;
                    new MutationObserver(() => window.emptied ||= group.querySelectorAll('.activity-step').length === 0)
                        .observe(document.querySelector('.messages-area'), { childList: true, subtree: true });
                }
                """);
            hub.Forget();
            hub.RefusesSteps = true;
            await hub.CutAsync();
            await Assertions.Expect(group.Locator(".activity-unread")).ToContainTextAsync("could not be loaded");
            await Assertions.Expect(group.Locator(".activity-step")).ToHaveCountAsync(Calls * 2);

            hub.RefusesSteps = false;
            await group.GetByText("Try again").ClickAsync();
            await Assertions.Expect(group.Locator(".activity-unread")).ToHaveCountAsync(0);
            await Eventually.Until(() => hub.Heard().Contains("out 2."), "the opened group's steps to be read again");
            await Assertions.Expect(group.Locator(".activity-step")).ToHaveCountAsync(Calls * 2);
            await Assertions.Expect(call.Locator(".terminal-out")).ToContainTextAsync("out 2.1 ");
            (await page.EvaluateAsync<bool>("() => window.emptied")).ShouldBeFalse();
            hub.Heard().ShouldNotContain("out 1.");
        }, spoilsIt: true);
    }

    // The page's connection to the hub: what it was sent, and a hand in what it is answered.
    private sealed class HubWire
    {
        private readonly List<string> _heard = [];
        private readonly ConcurrentQueue<IWebSocketRoute> _sockets = new();

        public bool RefusesSteps { get; set; }

        public static async Task<HubWire> OnAsync(IPage page)
        {
            var wire = new HubWire();
            await page.RouteWebSocketAsync(new Regex("/hubs/chat"), socket => wire.Carry(socket));
            return wire;
        }

        public string Heard()
        {
            lock (_heard)
            {
                return string.Concat(_heard);
            }
        }

        public void Forget()
        {
            lock (_heard)
            {
                _heard.Clear();
            }
        }

        public Task CutAsync() => QueueE2E.CutAsync(_sockets);

        private void Carry(IWebSocketRoute socket)
        {
            _sockets.Enqueue(socket);
            var hub = socket.ConnectToServer();
            socket.OnMessage(frame =>
            {
                if (RefusesSteps && frame.Text is { } asked && asked.Contains("\"target\":\"GetSteps\""))
                {
                    var id = Regex.Match(asked, "\"invocationId\":\"([^\"]+)\"").Groups[1].Value;
                    socket.Send($$"""{"type":3,"invocationId":"{{id}}","error":"refused"}""" + '\u001e');
                    return;
                }

                Pass(frame, hub);
            });
            hub.OnMessage(frame =>
            {
                lock (_heard)
                {
                    _heard.Add(frame.Text ?? "");
                }

                Pass(frame, socket);
            });
        }

        private static void Pass(IWebSocketFrame frame, IWebSocketRoute to)
        {
            if (frame.Text is { } text)
            {
                to.Send(text);
            }
            else
            {
                to.Send(frame.Binary!);
            }
        }
    }
}