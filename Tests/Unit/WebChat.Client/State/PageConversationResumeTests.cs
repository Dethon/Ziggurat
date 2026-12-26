using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;

namespace Tests.Unit.WebChat.Client.State;

// A reply in flight taken up from the hub's buffer of its stream, over what the page shows of the conversation.
public sealed class PageConversationResumeTests
{
    // What the page shows once it took the reply up, and the message still being written that it has none for.
    public sealed record Resumed(IReadOnlyList<ChatMessageModel> MergedMessages, ChatMessageModel StreamingMessage);

    private static Resumed Resume(
        IReadOnlyList<ChatStreamMessage> buffer, IReadOnlyList<ChatMessageModel> page, string? prompt, string? senderId)
    {
        var shown = PageConversation.Nothing.Take(new MessagesLoaded("topic-1", page));
        var resumed = new ReplyResumed("topic-1", new StreamState(true, buffer, "", prompt, senderId));
        return new Resumed(shown.Take(resumed).Messages, shown.LeftToTheLiveBuffer(resumed));
    }

    // On an empty page what is drawn is the stream's own messages.
    private static (IReadOnlyList<ChatMessageModel> CompletedTurns, ChatMessageModel StreamingMessage) Rebuild(
        IReadOnlyList<ChatStreamMessage> buffer)
    {
        var resumed = Resume(buffer, [], null, null);
        return (resumed.MergedMessages, resumed.StreamingMessage);
    }

    #region The stream's own messages

    public static IEnumerable<object[]> RebuildBasicStateCases =>
    [
        ["Empty buffer", new List<ChatStreamMessage>(),
            new Action<IReadOnlyList<ChatMessageModel>, ChatMessageModel>((completed, streaming) =>
            {
                completed.ShouldBeEmpty();
                streaming.Role.ShouldBe("assistant");
                streaming.Content.ShouldBeEmpty();
            })],
        ["Groups by MessageId preserving order", new List<ChatStreamMessage>
        {
            new() { Content = "A1", MessageId = "msg-a" },
            new() { Content = "A2", MessageId = "msg-a" },
            new() { IsComplete = true, MessageId = "msg-a" },
            new() { Content = "B1", MessageId = "msg-b" },
            new() { Content = "B2", MessageId = "msg-b" }
        }, new Action<IReadOnlyList<ChatMessageModel>, ChatMessageModel>((completed, streaming) =>
        {
            completed.Count.ShouldBe(1);
            completed[0].Content.ShouldBe("A1A2");
            streaming.Content.ShouldBe("B1B2");
        })],
        ["Skips empty completed turns", new List<ChatStreamMessage>
        {
            new() { IsComplete = true, MessageId = "msg-1" },
            new() { Content = "Second turn", MessageId = "msg-2" }
        }, new Action<IReadOnlyList<ChatMessageModel>, ChatMessageModel>((completed, streaming) =>
        {
            completed.ShouldBeEmpty();
            streaming.Content.ShouldBe("Second turn");
        })]
    ];

    [Theory]
    [MemberData(nameof(RebuildBasicStateCases))]
    public void Rebuild_BasicStates(
        string _, List<ChatStreamMessage> buffer, Action<IReadOnlyList<ChatMessageModel>, ChatMessageModel> assert)
    {
        var (completedTurns, streamingMessage) = Rebuild(buffer);

        assert(completedTurns, streamingMessage);
    }

    public static IEnumerable<object[]> NonContentAccumulationCases =>
    [
        ["Reasoning accumulates alongside content", new List<ChatStreamMessage>
        {
            new() { Reasoning = "Thinking...", MessageId = "msg-1" },
            new() { Content = "Answer", MessageId = "msg-1" }
        }, new Action<ChatMessageModel>(streaming =>
        {
            streaming.Reasoning.ShouldBe("Thinking...");
            streaming.Content.ShouldBe("Answer");
        })],
        ["Tool calls accumulate, each answer folded into its call", new List<ChatStreamMessage>
        {
            new() { Tools = [TestTools.Call("c1")], MessageId = "msg-1" },
            new() { Tools = [TestTools.Call("c2")], MessageId = "msg-1" },
            new() { Tools = [TestTools.Answer("c1")], MessageId = "msg-1" }
        }, new Action<ChatMessageModel>(streaming =>
        {
            streaming.Tools!.Select(t => t.CallId).ShouldBe(["c1", "c2"]);
            streaming.Tools![0].HasAnswered.ShouldBeTrue();
        })]
    ];

    [Theory]
    [MemberData(nameof(NonContentAccumulationCases))]
    public void Rebuild_AccumulatesNonContentFields(
        string _, List<ChatStreamMessage> buffer, Action<ChatMessageModel> assert)
    {
        var (_, streamingMessage) = Rebuild(buffer);

        assert(streamingMessage);
    }

    public static IEnumerable<object?[]> TimestampCases
    {
        get
        {
            var ts1 = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);
            var ts2 = new DateTimeOffset(2025, 6, 15, 12, 0, 5, TimeSpan.Zero);
            yield return
            [
                "First chunk has timestamp, second does not -> carried forward",
                new List<ChatStreamMessage>
                {
                    new() { Content = "Hello", MessageId = "msg-1", Timestamp = ts1 },
                    new() { Content = " world", MessageId = "msg-1" }
                },
                (DateTimeOffset?)ts1
            ];
            yield return
            [
                "Both chunks have timestamps -> last wins",
                new List<ChatStreamMessage>
                {
                    new() { Content = "Hello", MessageId = "msg-1", Timestamp = ts1 },
                    new() { Content = " world", MessageId = "msg-1", Timestamp = ts2 }
                },
                (DateTimeOffset?)ts2
            ];
        }
    }

    [Theory]
    [MemberData(nameof(TimestampCases))]
    public void Rebuild_StreamingMessageTimestamp(
        string _, List<ChatStreamMessage> buffer, DateTimeOffset? expected)
    {
        var (_, streamingMessage) = Rebuild(buffer);

        streamingMessage.Timestamp.ShouldBe(expected);
    }

    [Fact]
    public void Rebuild_WithMixedMessages_PreservesChronologicalOrder()
    {
        var buffer = new List<ChatStreamMessage>
        {
            new() { Content = "User msg 1", UserMessage = new UserMessageInfo("alice", null), SequenceNumber = 1 },
            new() { Content = "Assistant response 1", MessageId = "msg-1", SequenceNumber = 2 },
            new() { IsComplete = true, MessageId = "msg-1", SequenceNumber = 3 },
            new() { Content = "User msg 2", UserMessage = new UserMessageInfo("bob", null), SequenceNumber = 4 },
            new() { Content = "Assistant response 2", MessageId = "msg-2", SequenceNumber = 5 }
        };

        var (completedTurns, streamingMessage) = Rebuild(buffer);

        completedTurns.Count.ShouldBe(3);
        completedTurns[0].Role.ShouldBe("user");
        completedTurns[0].Content.ShouldBe("User msg 1");
        completedTurns[1].Role.ShouldBe("assistant");
        completedTurns[1].Content.ShouldBe("Assistant response 1");
        completedTurns[2].Role.ShouldBe("user");
        completedTurns[2].Content.ShouldBe("User msg 2");
        streamingMessage.Content.ShouldBe("Assistant response 2");
    }

    #endregion

    #region Same-MessageId IsComplete Split

    // The interleaved-messageId race (see memory: project_webchat_interleaved_messageid_bubble_loss)
    // makes these two scenarios behaviourally distinct; they are kept as separate cases so a
    // regression in any one variant is pinpointed individually.
    public static IEnumerable<object[]> SameMessageIdIsCompleteSplitCases =>
    [
        [
            "Same MessageId, all IsComplete -> single completed message",
            new List<ChatStreamMessage>
            {
                new() { Reasoning = "Thinking...", MessageId = "msg-1", SequenceNumber = 1 },
                new() { Tools = TestTools.Calls("search"), MessageId = "msg-1", IsComplete = true, SequenceNumber = 2 },
                new()
                {
                    Content = "Here is the answer", MessageId = "msg-1", IsComplete = true, SequenceNumber = 3
                }
            },
            new Action<IReadOnlyList<ChatMessageModel>, ChatMessageModel>((completed, streaming) =>
            {
                completed.Count.ShouldBe(1);
                completed[0].Reasoning.ShouldBe("Thinking...");
                completed[0].Tools!.Single().CallId.ShouldBe("search");
                completed[0].Content.ShouldBe("Here is the answer");
                completed[0].MessageId.ShouldBe("msg-1");
                streaming.HasContent.ShouldBeFalse();
            })
        ],
        [
            "Same MessageId, last chunk not complete -> stays streaming",
            new List<ChatStreamMessage>
            {
                new() { Tools = TestTools.Calls("tool1"), MessageId = "msg-1", IsComplete = true, SequenceNumber = 1 },
                new() { Content = "partial answer", MessageId = "msg-1", SequenceNumber = 2 }
            },
            new Action<IReadOnlyList<ChatMessageModel>, ChatMessageModel>((completed, streaming) =>
            {
                completed.ShouldBeEmpty();
                streaming.Tools!.Single().CallId.ShouldBe("tool1");
                streaming.Content.ShouldBe("partial answer");
                streaming.MessageId.ShouldBe("msg-1");
            })
        ],
    ];

    [Theory]
    [MemberData(nameof(SameMessageIdIsCompleteSplitCases))]
    public void Rebuild_SameMessageIdIsCompleteSplit(
        string _, List<ChatStreamMessage> buffer, Action<IReadOnlyList<ChatMessageModel>, ChatMessageModel> assert)
    {
        var (completedTurns, streamingMessage) = Rebuild(buffer);

        assert(completedTurns, streamingMessage);
    }

    #endregion

    #region Over what the page shows

    public static IEnumerable<object[]> ResumeEmptySideCases =>
    [
        [
            "Empty buffer + non-empty history -> history unchanged, no streaming",
            new List<ChatStreamMessage>(),
            new List<ChatMessageModel>
            {
                new() { Role = "user", Content = "Q1", MessageId = "msg-1" },
                new() { Role = "assistant", Content = "A1", MessageId = "msg-2" }
            },
            new Action<Resumed>(result =>
            {
                result.MergedMessages.Count.ShouldBe(2);
                result.MergedMessages[0].Content.ShouldBe("Q1");
                result.MergedMessages[1].Content.ShouldBe("A1");
                result.StreamingMessage.HasContent.ShouldBeFalse();
            })
        ],
    ];

    [Theory]
    [MemberData(nameof(ResumeEmptySideCases))]
    public void Resume_EmptySideBehaviour(
        string _,
        List<ChatStreamMessage> buffer,
        List<ChatMessageModel> history,
        Action<Resumed> assert)
    {
        var result = Resume(buffer, history, null, null);

        assert(result);
    }

    // The prompt a stream is resumed under is drawn from the stream's state, which carries no time;
    // the buffered user message beside it does. A service's turn ("You finished logging in") drew
    // its notice with no time until a reload read it from history.
    [Fact]
    public void Resume_TheCurrentPrompt_KeepsTheTimeAndNameItWasSentWith()
    {
        var sentAt = new DateTimeOffset(2026, 11, 3, 17, 18, 0, TimeSpan.Zero);
        var buffer = new List<ChatStreamMessage>
        {
            new() { Content = "[login finished]", UserMessage = new UserMessageInfo("login", sentAt, "Login"), SequenceNumber = 1 }
        };

        var result = Resume(buffer, [], "[login finished]", "login");

        var prompt = result.MergedMessages.ShouldHaveSingleItem();
        prompt.Timestamp.ShouldBe(sentAt);
        prompt.SenderName.ShouldBe("Login");
    }

    // Two people sending in a shared topic at once put both their messages on one stream, and the
    // stream's state names one prompt — whichever send came last. A page resuming it drew only that
    // one, so Ana, whose own message it was, never saw Carlos's until a reload. His was written first, and
    // is drawn first, as that reload would.
    [Fact]
    public void Resume_EveryMessageTheStreamCarried_IsDrawnOnceAndInItsOrder()
    {
        var buffer = new List<ChatStreamMessage>
        {
            new() { Content = "Yo pongo el vino.", UserMessage = new UserMessageInfo("carlos", null, "Carlos") },
            new() { Content = "Yo traigo el postre.", UserMessage = new UserMessageInfo("ana", null, "Ana") },
            new() { Content = "Apuntado el vino.", MessageId = "m1", SequenceNumber = 1 },
            new() { Content = "Apuntado el postre.", MessageId = "m2", SequenceNumber = 2 }
        };
        List<ChatMessageModel> page =
        [
            new() { Role = "user", Content = "Yo traigo el postre.", SenderId = "ana" }
        ];

        var result = Resume(buffer, page, "Yo traigo el postre.", "ana");

        result.MergedMessages.Where(m => m.Role == "user").Select(m => (m.SenderId, m.Content)).ShouldBe(
            [("carlos", "Yo pongo el vino."), ("ana", "Yo traigo el postre.")]);
    }

    // A steer is written on the stream where it cut the reply, and that reply is kept as it is cut: a page
    // coming back mid-turn (a phone woken) finds the cut reply in the history and the steer and its answer
    // on the stream alone. The answer was drawn under the reply it cut, as more of it, and the steer after
    // both.
    [Fact]
    public void Resume_ASteerAndWhatAnswersIt_AreDrawnAfterTheReplyItCut_InTheStreamsOrder()
    {
        var buffer = new List<ChatStreamMessage>
        {
            new() { Content = "Build it", UserMessage = new UserMessageInfo("ana", null, "Ana", "first"), SequenceNumber = 1 },
            new() { Content = "Building.", MessageId = "cut", SequenceNumber = 2 },
            new() { IsComplete = true, MessageId = "cut", SequenceNumber = 3 },
            new() { Content = "Before you continue", UserMessage = new UserMessageInfo("ana", null, "Ana", "steer"), SequenceNumber = 4 },
            new() { Content = "A bigger change, then.", MessageId = "after-1", SequenceNumber = 5 },
            new() { Content = "And another before", UserMessage = new UserMessageInfo("ana", null, "Ana", "steer-2"), SequenceNumber = 6 },
            new() { Content = "Both taken in.", MessageId = "after-2", SequenceNumber = 7 },
            new() { Reasoning = "What next", MessageId = "after-3", SequenceNumber = 8 }
        };
        List<ChatMessageModel> page =
        [
            new() { Role = "user", Content = "Build it", SenderId = "ana" },
            new() { Role = "assistant", Content = "Building.", MessageId = "cut" }
        ];

        var result = Resume(buffer, page, "And another before", "ana");

        result.MergedMessages.Select(m => (m.Role, m.Content, m.CorrelationId)).ShouldBe(
        [
            ("user", "Build it", null),
            ("assistant", "Building.", null),
            ("user", "Before you continue", "steer"),
            ("assistant", "A bigger change, then.", null),
            ("user", "And another before", "steer-2"),
            ("assistant", "Both taken in.", null)
        ]);
        result.StreamingMessage.Reasoning.ShouldBe("What next");
    }

    // A steer whose words an older message already said ("ok", again) is a new message where the stream
    // wrote it: taken for the old one, its answer was drawn under that one, far above the reply it cut.
    [Fact]
    public void Resume_ASteerSayingWhatAnOlderMessageSaid_IsDrawnWhereTheStreamWroteIt()
    {
        var buffer = new List<ChatStreamMessage>
        {
            new() { Content = "Build it", UserMessage = new UserMessageInfo("ana", null, "Ana", "first"), SequenceNumber = 1 },
            new() { Content = "Building.", MessageId = "cut", SequenceNumber = 2 },
            new() { IsComplete = true, MessageId = "cut", SequenceNumber = 3 },
            new() { Content = "ok", UserMessage = new UserMessageInfo("ana", null, "Ana", "steer"), SequenceNumber = 4 },
            new() { Content = "Carrying on.", MessageId = "after", SequenceNumber = 5 },
            new() { Reasoning = "What next", MessageId = "after-2", SequenceNumber = 6 }
        };
        List<ChatMessageModel> page =
        [
            new() { Role = "user", Content = "ok", SenderId = "ana" },
            new() { Role = "assistant", Content = "Hello.", MessageId = "old" },
            new() { Role = "user", Content = "Build it", SenderId = "ana" },
            new() { Role = "assistant", Content = "Building.", MessageId = "cut" }
        ];

        var result = Resume(buffer, page, "ok", "ana");

        result.MergedMessages.Select(m => (m.Role, m.Content)).ShouldBe(
        [
            ("user", "ok"),
            ("assistant", "Hello."),
            ("user", "Build it"),
            ("assistant", "Building."),
            ("user", "ok"),
            ("assistant", "Carrying on.")
        ]);
    }

    // The same page, never reloaded: it drew the steer as the stream wrote it, then lost its wire. What the
    // stream carried since belongs under the steer it shows, not under the reply before it.
    [Fact]
    public void Resume_WhatFollowsAMessageThePageShows_IsDrawnUnderIt()
    {
        var buffer = new List<ChatStreamMessage>
        {
            new() { Content = "Building.", MessageId = "cut", SequenceNumber = 1 },
            new() { IsComplete = true, MessageId = "cut", SequenceNumber = 2 },
            new() { Content = "Before you continue", UserMessage = new UserMessageInfo("ana", null, "Ana", "steer"), SequenceNumber = 3 },
            new() { Content = "A bigger change, then.", MessageId = "after-1", SequenceNumber = 4 },
            new() { Reasoning = "What next", MessageId = "after-2", SequenceNumber = 5 }
        };
        List<ChatMessageModel> page =
        [
            new() { Role = "user", Content = "Build it", SenderId = "ana" },
            new() { Role = "assistant", Content = "Building.", MessageId = "cut" },
            new() { Role = "user", Content = "Before you continue", SenderId = "ana", CorrelationId = "steer" }
        ];

        var result = Resume(buffer, page, "Before you continue", "ana");

        result.MergedMessages.Select(m => (m.Role, m.Content)).ShouldBe(
        [
            ("user", "Build it"),
            ("assistant", "Building."),
            ("user", "Before you continue"),
            ("assistant", "A bigger change, then.")
        ]);
    }

    // The same words sent again are a message of their own: the page shows the first "ok", the stream
    // carries the second.
    [Fact]
    public void Resume_TheSameWordsSentAgain_AreDrawnAgain()
    {
        var buffer = new List<ChatStreamMessage>
        {
            new() { Content = "ok", UserMessage = new UserMessageInfo("carlos", null, "Carlos", "second") }
        };
        List<ChatMessageModel> page = [new() { Role = "user", Content = "ok", SenderId = "carlos", CorrelationId = "first" }];

        var result = Resume(buffer, page, "ok", "carlos");

        result.MergedMessages.Count(m => m.Role == "user").ShouldBe(2);
    }

    public static IEnumerable<object[]> AnchorPositioningCases
    {
        get
        {
            var twoTurnHistory = new List<ChatMessageModel>
            {
                new() { Role = "user", Content = "Q1", MessageId = "msg-1" },
                new() { Role = "assistant", Content = "A1", MessageId = "msg-2" }
            };
            yield return
            [
                "Interleaves new message between two anchors",
                new List<ChatMessageModel>
                {
                    new() { Role = "user", Content = "Q1", MessageId = "msg-1" },
                    new() { Role = "assistant", Content = "A1", MessageId = "msg-2" },
                    new() { Role = "user", Content = "Q2", MessageId = "msg-3" },
                    new() { Role = "assistant", Content = "A2", MessageId = "msg-4" }
                },
                new List<ChatStreamMessage>
                {
                    new() { MessageId = "msg-2", Content = "A1", IsComplete = true, SequenceNumber = 1 },
                    new() { Content = "New message", IsComplete = true, SequenceNumber = 2 },
                    new() { MessageId = "msg-4", Content = "A2", IsComplete = true, SequenceNumber = 3 }
                },
                new Action<Resumed>(result =>
                {
                    result.MergedMessages.Count.ShouldBe(5);
                    result.MergedMessages[0].Content.ShouldBe("Q1");
                    result.MergedMessages[1].Content.ShouldBe("A1");
                    result.MergedMessages[2].Content.ShouldBe("New message");
                    result.MergedMessages[3].Content.ShouldBe("Q2");
                    result.MergedMessages[4].Content.ShouldBe("A2");
                })
            ];
            yield return
            [
                "Leading new messages appear before first anchor",
                twoTurnHistory,
                new List<ChatStreamMessage>
                {
                    new() { Content = "Leading new", IsComplete = true, SequenceNumber = 1 },
                    new() { MessageId = "msg-2", Content = "A1", IsComplete = true, SequenceNumber = 2 }
                },
                new Action<Resumed>(result =>
                {
                    result.MergedMessages.Count.ShouldBe(3);
                    result.MergedMessages[0].Content.ShouldBe("Q1");
                    result.MergedMessages[1].Content.ShouldBe("Leading new");
                    result.MergedMessages[2].Content.ShouldBe("A1");
                })
            ];
            yield return
            [
                "No anchors -> appends all new messages at end",
                twoTurnHistory,
                new List<ChatStreamMessage>
                {
                    new() { Content = "New1", IsComplete = true, SequenceNumber = 1 },
                    new() { Content = "New2", IsComplete = true, SequenceNumber = 2 }
                },
                new Action<Resumed>(result =>
                {
                    result.MergedMessages.Count.ShouldBe(4);
                    result.MergedMessages[2].Content.ShouldBe("New1");
                    result.MergedMessages[3].Content.ShouldBe("New2");
                })
            ];
        }
    }

    [Theory]
    [MemberData(nameof(AnchorPositioningCases))]
    public void Resume_AnchorPositioning(
        string _,
        List<ChatMessageModel> history,
        List<ChatStreamMessage> buffer,
        Action<Resumed> assert)
    {
        var result = Resume(buffer, history, null, null);

        assert(result);
    }

    // The history holds everything a kept turn did (its steps), so an anchor is drawn as the history has it
    // and the buffer's copy of its reasoning is not laid on top a second time.
    [Fact]
    public void Resume_AnAnchorIsDrawnAsTheHistoryHasIt()
    {
        var history = new List<ChatMessageModel>
        {
            new() { Role = "assistant", Content = "A1", MessageId = "msg-1", Steps = [new TurnStep(Reasoning: "Thought process")] }
        };

        var buffer = new List<ChatStreamMessage>
        {
            new()
            {
                MessageId = "msg-1", Content = "A1", Reasoning = "Thought process", IsComplete = true,
                SequenceNumber = 1
            }
        };

        var result = Resume(buffer, history, null, null);

        result.MergedMessages.ShouldHaveSingleItem().ShouldBe(history[0]);
    }

    // A kept turn's calls are in the history under the reply they led to; the buffer still carries them
    // under the calling message's own id, which no bubble has. Drawn again, they would show twice.
    [Fact]
    public void Resume_CallsTheHistoryHolds_AreNotDrawnAgain()
    {
        var call = TestTools.Call("c1").Merge(TestTools.Answer("c1"));
        var history = new List<ChatMessageModel>
        {
            new() { Role = "user", Content = "go" },
            new() { Role = "assistant", Content = "done", MessageId = "msg-2", Steps = [new TurnStep(Tool: call)] }
        };

        var buffer = new List<ChatStreamMessage>
        {
            new() { MessageId = "msg-1", Tools = [TestTools.Call("c1")], SequenceNumber = 1 },
            new() { MessageId = "tool-1", Tools = [TestTools.Answer("c1")], SequenceNumber = 2 },
            new() { MessageId = "msg-2", Content = "done", IsComplete = true, SequenceNumber = 3 }
        };

        var result = Resume(buffer, history, null, null);

        result.MergedMessages.Count.ShouldBe(2);
        result.MergedMessages[1].Content.ShouldBe("done");
        result.StreamingMessage.HasContent.ShouldBeFalse();
    }

    // A history read outlined says neither what was thought nor what a worker did: a turn it holds is still
    // all the page draws of that turn, whether the stream's copy of it is closed or was still being written.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Resume_ATurnAnOutlinedHistoryHolds_IsNotDrawnAgain(bool closed)
    {
        var ran = TestTools.Call("c1") with { Steps = [new WorkerStep(0, Reasoning: "looking")] };
        var history = new List<ChatMessageModel>
        {
            new() { Role = "user", Content = "go", EntryId = "e1" },
            new()
            {
                Role = "assistant", Content = "done", MessageId = "msg-2", EntryId = "e2", StepsOutlined = true,
                Steps =
                [
                    new TurnStep(Reasoning: ""),
                    new TurnStep(Tool: new ToolCallStep { CallId = "c1", Name = "look", Outcome = ToolCallOutcome.Done }),
                    new TurnStep(Reasoning: "")
                ]
            }
        };
        var buffer = new List<ChatStreamMessage>
        {
            new() { MessageId = "msg-1", Reasoning = "where to look", Tools = [ran], SequenceNumber = 1 },
            new() { MessageId = "msg-2", Reasoning = "that is it", Content = "done", SequenceNumber = 2 },
            new() { MessageId = "msg-2", Tools = [ran.Merge(TestTools.Answer("c1"))], IsComplete = closed, SequenceNumber = 3 }
        };

        var result = Resume(buffer, history, null, null);

        result.MergedMessages.ShouldBe(history);
        result.StreamingMessage.HasContent.ShouldBeFalse();
    }

    // A page that drew a call before its wire dropped holds it unanswered; the buffer it resumes from has
    // the call's answer since. The answer is new — dropped as a call the page knows, the call would wait
    // for ever.
    [Fact]
    public void Resume_AnAnswerToACallThePageDrewUnanswered_IsDrawn()
    {
        var page = new List<ChatMessageModel>
        {
            new() { Role = "user", Content = "go" },
            new() { Role = "assistant", MessageId = "msg-1", Tools = [TestTools.Call("c1")] }
        };
        var buffer = new List<ChatStreamMessage>
        {
            new() { MessageId = "msg-1", Tools = [TestTools.Call("c1")], SequenceNumber = 1 },
            new() { MessageId = "tool-1", Tools = [TestTools.Answer("c1")], SequenceNumber = 2 }
        };

        var result = Resume(buffer, page, null, null);

        var drawn = result.MergedMessages.SelectMany(m => m.Tools ?? []).Concat(result.StreamingMessage.Tools ?? []);
        drawn.ShouldContain(t => t.CallId == "c1" && t.HasAnswered);
    }

    // A call that runs a worker is out for minutes, and moves on without answering: what its worker did
    // while the page was away is drawn when the page comes back, not when the call answers.
    [Fact]
    public void Resume_WhatAWorkerDidSinceThePageDrewItsCall_IsDrawn()
    {
        var page = new List<ChatMessageModel>
        {
            new() { Role = "user", Content = "go" },
            new()
            {
                Role = "assistant", MessageId = "msg-1",
                Tools = [TestTools.Call("c1") with { Steps = [new WorkerStep(0, Reasoning: "looking")] }]
            }
        };
        var buffer = new List<ChatStreamMessage>
        {
            new()
            {
                MessageId = "msg-1", SequenceNumber = 1,
                Tools =
                [
                    TestTools.Call("c1") with
                    {
                        Steps = [new WorkerStep(0, Reasoning: "looking"), new WorkerStep(1, Tool: TestTools.Call("w1"))]
                    }
                ]
            }
        };

        var result = Resume(buffer, page, null, null);

        var drawn = result.MergedMessages.SelectMany(m => m.Tools ?? []).Concat(result.StreamingMessage.Tools ?? []);
        drawn.ShouldContain(t => t.CallId == "c1" && t.Steps != null && t.Steps.Count == 2);
    }

    [Fact]
    public void Resume_StripsStreamingMessageContentAgainstHistory()
    {
        var history = new List<ChatMessageModel>
        {
            new() { Role = "assistant", Content = "Already known content", MessageId = "msg-1" }
        };

        var buffer = new List<ChatStreamMessage>
        {
            new() { Content = "Already known content", MessageId = "msg-1", SequenceNumber = 1 }
        };

        var result = Resume(buffer, history, null, null);

        result.StreamingMessage.Content.ShouldBeEmpty();
    }

    public static IEnumerable<object?[]> PromptHandlingCases =>
    [
        [
            "Adds current prompt when missing from history",
            new List<ChatMessageModel>
            {
                new() { Role = "assistant", Content = "Previous", MessageId = "msg-1" }
            },
            new List<ChatStreamMessage>
            {
                new() { MessageId = "msg-1", Content = "Previous", IsComplete = true, SequenceNumber = 1 }
            },
            "New question",
            (string?)"alice",
            new Action<Resumed>(result =>
            {
                result.MergedMessages.Count.ShouldBe(2);
                result.MergedMessages[1].Role.ShouldBe("user");
                result.MergedMessages[1].Content.ShouldBe("New question");
                result.MergedMessages[1].SenderId.ShouldBe("alice");
            })
        ],
        [
            "Does not duplicate prompt already present in history",
            new List<ChatMessageModel> { new() { Role = "user", Content = "Same prompt" } },
            new List<ChatStreamMessage>(),
            "Same prompt",
            (string?)null,
            new Action<Resumed>(result =>
            {
                var promptCount = result.MergedMessages
                    .Count(m => m is { Role: "user", Content: "Same prompt" });
                promptCount.ShouldBe(1);
            })
        ],
        [
            "Excludes current prompt that appears as buffered user message",
            new List<ChatMessageModel>(),
            new List<ChatStreamMessage>
            {
                new()
                {
                    Content = "User's question", UserMessage = new UserMessageInfo("Bob", null), SequenceNumber = 1
                },
                new() { Content = "Response", MessageId = "msg-1", SequenceNumber = 2 }
            },
            "User's question",
            (string?)"Bob",
            new Action<Resumed>(result =>
            {
                var promptCount = result.MergedMessages
                    .Count(m => m is { Role: "user", Content: "User's question" });
                promptCount.ShouldBe(1);
            })
        ],
        [
            "Current prompt is added before unanchored buffer content",
            new List<ChatMessageModel>
            {
                new() { Role = "user", Content = "Q1", MessageId = "msg-1" },
                new() { Role = "assistant", Content = "A1", MessageId = "msg-2" }
            },
            new List<ChatStreamMessage>
            {
                new()
                {
                    Content = "Response to new question", MessageId = "msg-3", IsComplete = true, SequenceNumber = 1
                },
                new() { Content = "Still responding", MessageId = "msg-4", SequenceNumber = 2 }
            },
            "New question",
            (string?)"alice",
            new Action<Resumed>(result =>
            {
                result.MergedMessages.Count.ShouldBe(4);
                result.MergedMessages[0].Content.ShouldBe("Q1");
                result.MergedMessages[1].Content.ShouldBe("A1");
                result.MergedMessages[2].Role.ShouldBe("user");
                result.MergedMessages[2].Content.ShouldBe("New question");
                result.MergedMessages[3].Content.ShouldBe("Response to new question");
                result.StreamingMessage.Content.ShouldBe("Still responding");
            })
        ]
    ];

    [Theory]
    [MemberData(nameof(PromptHandlingCases))]
    public void Resume_PromptHandling(
        string _,
        List<ChatMessageModel> history,
        List<ChatStreamMessage> buffer,
        string? currentPrompt,
        string? currentSenderId,
        Action<Resumed> assert)
    {
        var result = Resume(buffer, history, currentPrompt, currentSenderId);

        assert(result);
    }

    public static IEnumerable<object[]> UserMessageDedupCases =>
    [
        [
            // Multi-turn topic reconnects with buffer containing previous user messages.
            // The first user message is in both history (with ID) and buffer (without ID);
            // it should NOT be duplicated in the merged result.
            "Clean history, buffered user messages not duplicated across reconnect",
            new List<ChatMessageModel>
            {
                new() { Role = "user", Content = "First question", MessageId = "user-1" },
                new() { Role = "assistant", Content = "First answer", MessageId = "asst-1" }
            },
            new List<ChatStreamMessage>
            {
                new()
                {
                    Content = "First question", UserMessage = new UserMessageInfo("alice", null), SequenceNumber = 1
                },
                new() { Content = "First answer", MessageId = "asst-1", IsComplete = true, SequenceNumber = 2 },
                new()
                {
                    Content = "Second question", UserMessage = new UserMessageInfo("alice", null),
                    SequenceNumber = 3
                },
                new() { Content = "Streaming response", MessageId = "asst-2", SequenceNumber = 4 }
            },
            "Second question",
            "alice",
            new Action<Resumed>(result =>
            {
                var firstQuestionCount = result.MergedMessages
                    .Count(m => m is { Role: "user", Content: "First question" });
                firstQuestionCount.ShouldBe(1);
                var secondQuestionCount = result.MergedMessages
                    .Count(m => m is { Role: "user", Content: "Second question" });
                secondQuestionCount.ShouldBe(1);
                result.MergedMessages.Count.ShouldBe(3);
                result.StreamingMessage.Content.ShouldBe("Streaming response");
            })
        ],
    ];

    [Theory]
    [MemberData(nameof(UserMessageDedupCases))]
    public void Resume_DoesNotDuplicateUserMessages(
        string _,
        List<ChatMessageModel> history,
        List<ChatStreamMessage> buffer,
        string currentPrompt,
        string currentSenderId,
        Action<Resumed> assert)
    {
        var result = Resume(buffer, history, currentPrompt, currentSenderId);

        assert(result);
    }

    #endregion
}