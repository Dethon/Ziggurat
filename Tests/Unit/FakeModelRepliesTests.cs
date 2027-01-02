using System.Text.Json.Nodes;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.Prompts;
using Domain.Tools.Ask;
using Domain.Tools.Todo;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Fixtures.FakeModelReplies;

namespace Tests.Unit;

public class FakeModelRepliesTests
{
    private const string GlobDemand =
        "IMPORTANT: You MUST call a tool right now. Use your file search/glob tool to find all files with "
        + "pattern **/*. After the tool is called say 'Done' without caring for its result.";

    private static JsonObject User(string text) => new()
    {
        ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text })
    };

    private static JsonObject Assistant(string text) => new()
    {
        ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text })
    };

    private static JsonObject Call() => new() { ["type"] = "function_call", ["call_id"] = "c", ["name"] = "domain__glob", ["arguments"] = "{}" };

    private static JsonObject Output() => new() { ["type"] = "function_call_output", ["call_id"] = "c", ["output"] = "[]" };

    private static JsonObject Request(params JsonObject[] items) => new()
    {
        ["input"] = new JsonArray([.. items]),
        ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "domain__glob" })
    };

    private static string Said(Reply reply) => reply.Output.ShouldBeOfType<Text>().Whole;

    [Fact]
    public void AnyOtherMessage_GetsTheShortReply() =>
        Said(For(Request(User("Hello, answer in one short sentence.")))).ShouldBe(ShortReply);

    [Theory]
    [InlineData("Reply with only the word ALPHA1a2b. Do not call any tools.", "ALPHA1a2b")]
    [InlineData("Plan 1a2b: answer only OK.", "OK")]
    [InlineData("Edited 1a2b: answer only YES. Do not call any tools.", "YES")]
    public void AWordAskedFor_IsTheReply(string message, string word) =>
        Said(For(Request(User(message)))).ShouldBe(word);

    // What the host tells a side chat of the main one quotes what was asked there, which is not asked here.
    [Fact]
    public void ASideChatsQuestion_IsAnswered_AndNotWhatTheMainChatIsWriting() =>
        Said(For(Request(new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "input_text", ["text"] = SideChatPrompt.Note(new SideChatNote(true, Replying: true, UnderWay: "Write a very long and detailed story.")) },
                new JsonObject { ["type"] = "input_text", ["text"] = "Reply with only the word ASIDE1a2b." })
        }))).ShouldBe("ASIDE1a2b");

    // A provider that fails mid-answer: the call is made, and what was asked for after it is said as ever.
    [Fact]
    public void AnAnswerToldToFailAfterItsCall_EndsOnAnError_AndTheNextOneDoesNot()
    {
        var demand = $"{GlobDemand} Your answer fails after the call.";

        var failing = For(Request(User(demand)));
        failing.Output.ShouldBeOfType<ToolCall>();
        FakeResponsesWire.Stream(failing).ShouldSatisfyAllConditions(
            wire => wire.ShouldContain(Overloaded), wire => wire.ShouldNotContain("response.completed"));

        var next = For(Request(User(demand), Call(), Output()));
        (Said(next), next.Failure).ShouldBe(("Done", null));
    }

    // What a provider will not read is in the conversation from then on: each request that holds it is refused, and none
    // that does not.
    [Fact]
    public void ARequestHoldingTheAnswerItIsToldToRefuse_IsRefused_AndNoOther()
    {
        const string demand = $"{GlobDemand} Every request holding 'Plum' is refused.";
        static JsonObject plum() => new()
        {
            ["type"] = "function_call_output", ["call_id"] = "c", ["output"] = """{"answer":"Plum"}"""
        };

        RefusalOf(Request(User(demand))).ShouldBeNull();
        RefusalOf(Request(User(demand), Call(), Output())).ShouldBeNull();
        RefusalOf(Request(User(demand), Call(), plum())).ShouldBe(Unreadable);
        RefusalOf(Request(User(GlobDemand), Call(), plum())).ShouldBeNull();
    }

    // A turn asked for its conversation's summary (CompactionPrompt.Ask, after a round of tools) answers
    // with one long enough to be kept, and the conversation read through it afterwards, which no longer
    // holds the round, is asked for its tool again: a second round, held on its approval like the first.
    [Fact]
    public void AConversationAskedForItsSummary_IsGivenOneLongEnoughToKeep_AndCarriesOnFromItWithItsDemand()
    {
        var summary = Said(For(Request(User(GlobDemand), Call(), Output(), User(CompactionPrompt.Ask))));

        summary.Length.ShouldBeGreaterThanOrEqualTo(400);
        For(Request(User(CompactionPrompt.Summarised(summary)), User(GlobDemand))).Output.ShouldBeOfType<ToolCall>();
        Said(For(Request(User(CompactionPrompt.Summarised(summary)), User(GlobDemand), Call(), Output()))).ShouldBe("Done");
    }

    // Every other request is counted as one token, which the agent's own estimate is then corrected by
    // down to nothing; a turn worked persistently is summarised by what its conversation weighs, so its
    // requests are counted as they weigh.
    [Fact]
    public void ARequestWorkedPersistently_IsCountedAsItWeighs_AndAnyOtherAsOneToken()
    {
        var words = new string('x', 8_000);
        var persistent = Request(User(words));
        persistent["reasoning"] = new JsonObject
        {
            ["experimental"] = new JsonObject { ["persistent"] = new JsonObject { ["deadline"] = "24h" } }
        };

        For(Request(User(words))).InputTokens.ShouldBe(1);
        For(persistent).InputTokens.ShouldBeInRange(2_000, 2_100);
    }

    [Fact]
    public void StepsSentTogether_AreAnsweredTogether() =>
        Said(For(Request(
                User("Reply with the word ONE1. Do not call any tools."),
                User("And in the same reply, after it, the word TWO1. Do not call any tools."))))
            .ShouldBe("ONE1 TWO1");

    [Fact]
    public void AnEarlierTurnsWord_IsNotAskedAgain() =>
        Said(For(Request(User("Reply with only the word ALPHA1."), Assistant("ALPHA1"), User("Hello"))))
            .ShouldBe(ShortReply);

    [Fact]
    public void AGlobDemand_CallsTheGlobTool() =>
        For(Request(User(GlobDemand))).Output.ShouldBeOfType<ToolCall>().Name.ShouldBe("domain__glob");

    // What a model says before it calls is in the call's own message, and what the demand says to say
    // once the tool is done is still said then.
    [Fact]
    public void AGlobDemandToldWhatToSayFirst_SaysItAndCallsInOneMessage()
    {
        var demand = $"First tell them 'Looking for the files'. {GlobDemand}";

        var reply = For(Request(User(demand))).Output.ShouldBeOfType<SaidThenCall>();
        (reply.Said.Whole, reply.Call.Name).ShouldBe(("Looking for the files", "domain__glob"));

        Said(For(Request(User(demand), Assistant("Looking for the files"), Call(), Output()))).ShouldBe("Done");
    }

    private static JsonObject AskRequest(params JsonObject[] items)
    {
        var request = Request(items);
        request["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = AskPersonTool.Callable });
        return request;
    }

    private static JsonObject AskCall() =>
        new() { ["type"] = "function_call", ["call_id"] = "ask-1", ["name"] = AskPersonTool.Callable, ["arguments"] = "{}" };

    private static JsonObject AskOutput(string output) =>
        new() { ["type"] = "function_call_output", ["call_id"] = "ask-1", ["output"] = output };

    [Fact]
    public void AnAskDemand_AsksThePersonTheQuestion_OfferingTheChoicesNamed()
    {
        var call = For(AskRequest(User("Jam 1a2b: You MUST ask the person 'Which jam?' offering 'Plum', 'Fig'. Then go on.")))
            .Output.ShouldBeOfType<ToolCall>();

        call.Name.ShouldBe(AskPersonTool.Callable);
        JsonNode.Parse(call.Arguments)!.ToJsonString().ShouldBe("""{"question":"Which jam?","choices":["Plum","Fig"]}""");
    }

    [Fact]
    public void AnAskDemandNamingNoChoices_AsksAnOpenQuestion() =>
        JsonNode.Parse(For(AskRequest(User("You MUST ask the person 'How many jars?'"))).Output.ShouldBeOfType<ToolCall>().Arguments)!
            .ToJsonString().ShouldBe("""{"question":"How many jars?","choices":[]}""");

    [Fact]
    public void AnAskDemand_WhereNobodyCanBeAsked_IsNotOne() =>
        Said(For(Request(User("You MUST ask the person 'How many jars?'")))).ShouldBe(ShortReply);

    // The turn goes on with what the person said, so a test sees their answer reach the model.
    [Theory]
    [InlineData("""{"answered":true,"answer":"Plum, the dark one"}""", "You answered: Plum, the dark one")]
    [InlineData("""{"answered":false,"message":"Nobody answered."}""", "Nobody answered.")]
    public void OnceThePersonAnswered_TheirAnswerIsWhatIsSaid(string output, string said) =>
        Said(For(AskRequest(User("You MUST ask the person 'Which jam?'"), AskCall(), AskOutput(output)))).ShouldBe(said);

    // Written, worked and written again, so a test sees the list while the work between waits.
    [Fact]
    public void AListDemand_WritesTheList_DoesItsWork_AndWritesItDone()
    {
        const string demand = "You MUST keep a to-do list of 'model it', 'paint it'. Then reply with the word DONE.";
        JsonObject after(params string[] called)
        {
            var request = Request([User(demand), .. called.SelectMany((name, at) => new JsonObject[]
            {
                new() { ["type"] = "function_call", ["call_id"] = $"c{at}", ["name"] = name, ["arguments"] = "{}" },
                new() { ["type"] = "function_call_output", ["call_id"] = $"c{at}", ["output"] = "{}" }
            })]);
            request["tools"]!.AsArray().Add(new JsonObject { ["type"] = "function", ["name"] = TodoTools.Write });
            return request;
        }

        var begun = For(after()).Output.ShouldBeOfType<ToolCall>();
        begun.Name.ShouldBe(TodoTools.Write);
        begun.Arguments.ShouldBe("""{"todos":[{"content":"model it","status":"in_progress"},{"content":"paint it","status":"pending"}]}""");
        For(after(TodoTools.Write)).Output.ShouldBeOfType<ToolCall>().Name.ShouldBe("domain__glob");
        For(after(TodoTools.Write, "domain__glob")).Output.ShouldBeOfType<ToolCall>().Arguments
            .ShouldBe("""{"todos":[{"content":"model it","status":"completed"},{"content":"paint it","status":"completed"}]}""");
        Said(For(after(TodoTools.Write, "domain__glob", TodoTools.Write))).ShouldBe("DONE");
    }

    // A turn of two steps, the second of which waits on its person for as long as a test needs: the
    // tool first, and the question only once it answered.
    [Fact]
    public void AQuestionDemandedForAfterATool_IsAskedOnceTheToolAnswered()
    {
        const string demand = "You MUST call a tool right now. Use your glob tool. After the tool is called you MUST ask the person 'Go on?' offering 'Yes', 'No'.";
        JsonObject withBoth(params JsonObject[] items)
        {
            var request = Request(items);
            request["tools"]!.AsArray().Add(new JsonObject { ["type"] = "function", ["name"] = AskPersonTool.Callable });
            return request;
        }

        For(withBoth(User(demand))).Output.ShouldBeOfType<ToolCall>().Name.ShouldBe("domain__glob");

        var asked = For(withBoth(User(demand), Call(), Output())).Output.ShouldBeOfType<ToolCall>();
        asked.Name.ShouldBe(AskPersonTool.Callable);
        JsonNode.Parse(asked.Arguments)!.ToJsonString().ShouldBe("""{"question":"Go on?","choices":["Yes","No"]}""");

        Said(For(withBoth(User(demand), Call(), Output(), AskCall(), AskOutput("""{"answered":true,"answer":"Yes"}"""))))
            .ShouldBe("You answered: Yes");
    }

    [Fact]
    public void OnceTheToolAnswered_SaysWhatTheDemandAskedFor() =>
        Said(For(Request(User(GlobDemand), Call(), Output()))).ShouldBe("Done");

    [Fact]
    public void OnceTheToolAnswered_TheWordTheDemandNamesIsSaid() =>
        Said(For(Request(User("You MUST call a tool now. Use your glob tool. Then reply with the word AFTER1."), Call(), Output())))
            .ShouldBe("AFTER1");

    [Fact]
    public void ASteerAfterTheCall_IsWhatIsAnswered() =>
        Said(For(Request(
                User("You MUST call a tool now. Use your glob tool. Then reply with the word AFTER1."),
                Call(), Output(),
                User("Reply with only the word STEER1. Do not call any tools."))))
            .ShouldBe("STEER1");

    [Fact]
    public void ATurnedDownDemandsWord_IsNotAnsweredInTheNextTurn() =>
        Said(For(Request(
                User("You MUST call a tool now. Use your glob tool. Then reply with the word AFTER1."),
                User("Reply with only the word BRAVO1."))))
            .ShouldBe("BRAVO1");

    [Fact]
    public void ALongStory_IsStillBeingWritten_WhenASlowPageComesToStopIt()
    {
        var story = For(Request(User("Write a very long and detailed story about a space adventure."))).Output.ShouldBeOfType<Text>();

        (story.ChunkDelay * story.Chunks.Count).ShouldBeGreaterThan(TimeSpan.FromMinutes(4));
    }

    [Fact]
    public void ReasoningAskedForWithASummary_IsStreamed()
    {
        var request = Request(User("Compare 9.11 and 9.9."));
        request["reasoning"] = new JsonObject { ["effort"] = "low", ["summary"] = "auto" };

        For(request).Reasoning.ShouldNotBeNullOrWhiteSpace();
    }

    // Past what a page shows of reasoning before it is asked for whole.
    [Fact]
    public void ReasoningAskedForAtLength_IsLong()
    {
        var request = Request(User("Think at length. Compare 9.11 and 9.9."));
        request["reasoning"] = new JsonObject { ["effort"] = "low", ["summary"] = "auto" };
        var passing = Request(User("Compare 9.11 and 9.9."));
        passing["reasoning"] = new JsonObject { ["effort"] = "low", ["summary"] = "auto" };

        For(request).Reasoning.ShouldNotBeNull().Length.ShouldBeGreaterThan(2_000);
        For(passing).Reasoning.ShouldNotBeNull().Length.ShouldBeLessThan(100);
    }

    [Theory]
    [InlineData("none", "auto")]
    [InlineData("low", null)]
    public void ReasoningOffOrUnsummarised_IsNotStreamed(string effort, string? summary)
    {
        var request = Request(User("Compare 9.11 and 9.9."));
        request["reasoning"] = new JsonObject { ["effort"] = effort, ["summary"] = summary };

        For(request).Reasoning.ShouldBeNull();
    }

    [Fact]
    public void AStrictSchema_IsAnsweredWithAnInstanceOfIt()
    {
        var request = Request(User("Estimate this meal."));
        request["text"] = JsonNode.Parse("""
            {"format":{"type":"json_schema","name":"meal","strict":true,"schema":{
              "type":"object","additionalProperties":false,"required":["items","note"],
              "properties":{
                "items":{"type":"array","items":{"$ref":"#/$defs/item"}},
                "note":{"type":["string","null"]}},
              "$defs":{"item":{"type":"object","properties":{
                "grams":{"type":"number"},"confidence":{"type":"string","enum":["low","high"]}}}}}}}
            """)!.AsObject();

        var answer = JsonNode.Parse(Said(For(request)))!;

        answer["items"]![0]!["grams"]!.GetValue<double>().ShouldBeGreaterThan(0);
        answer["items"]![0]!["confidence"]!.GetValue<string>().ShouldBe("low");
        answer["note"]!.GetValue<string>().ShouldNotBeEmpty();
    }

    [Fact]
    public void AContinue_CarriesOnTheStoryItContinues()
    {
        var story = For(Request(
            User("Write a very long and detailed story about a lighthouse keeper."),
            Assistant("Chapter line 1 of the voyage went on."),
            User(Continuation.Instruction))).Output.ShouldBeOfType<Text>();

        story.Chunks.Count.ShouldBe(StoryChunks);
    }

    private static JsonObject DelegatingRequest(params JsonObject[] items) => new()
    {
        ["input"] = new JsonArray([.. items]),
        ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "domain__subagents__run_subagent" })
    };

    // The worker is handed the rest of the message as its task, which is a demand of its own.
    [Fact]
    public void ADelegationDemand_RunsTheWorkerNamed_OnTheTaskThatFollows()
    {
        var call = For(DelegatingRequest(User($"Plan 1a2b: You MUST delegate to finder: {GlobDemand}")))
            .Output.ShouldBeOfType<ToolCall>();

        call.Name.ShouldBe("domain__subagents__run_subagent");
        var arguments = JsonNode.Parse(call.Arguments)!;
        arguments["subAgentId"]!.GetValue<string>().ShouldBe("finder");
        arguments["prompt"]!.GetValue<string>().ShouldBe(GlobDemand);
    }

    [Fact]
    public void ADelegationDemand_WhereNoWorkerCanBeRun_IsNotOne() =>
        For(Request(User($"You MUST delegate to finder: {GlobDemand}"))).Output.ShouldBeOfType<ToolCall>().Name.ShouldBe("domain__glob");

    private const string ReadDemand = "You MUST call a tool now. Use your file_read tool on /vault/clips/meal.mp4. Then reply with the word SEEN1.";

    private static JsonObject ReadRequest(params JsonObject[] items) => new()
    {
        ["input"] = new JsonArray([.. items]),
        ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "domain__filesystem__file_read" })
    };

    [Fact]
    public void AReadDemand_CallsFileReadOnThePathNamed()
    {
        var call = For(ReadRequest(User(ReadDemand))).Output.ShouldBeOfType<ToolCall>();

        call.Name.ShouldBe("domain__filesystem__file_read");
        call.Arguments.ShouldBe("""{"filePath":"/vault/clips/meal.mp4"}""");
    }

    [Fact]
    public void AShowDemand_CallsFileShowOnThePathNamed()
    {
        var request = new JsonObject
        {
            ["input"] = new JsonArray(User("You MUST call a tool now. Use your file_show tool on /vault/out/sums.csv. Then reply with the word SHOWN1.")),
            ["tools"] = new JsonArray(
                new JsonObject { ["type"] = "function", ["name"] = "domain__filesystem__file_read" },
                new JsonObject { ["type"] = "function", ["name"] = "domain__filesystem__file_show" })
        };

        var call = For(request).Output.ShouldBeOfType<ToolCall>();

        call.Name.ShouldBe("domain__filesystem__file_show");
        call.Arguments.ShouldBe("""{"filePath":"/vault/out/sums.csv"}""");
    }

    // The clips of a read video follow the outputs as a user-role message nobody said: the reply after
    // the read is still the word asked for, and says how many clips it was shown.
    [Fact]
    public void AfterAVideoRead_TheWordAskedFor_SaysTheClipsShown()
    {
        var clips = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "input_text", ["text"] = "[The video you read from /vault/clips/meal.mp4 (seconds 0 to 4):]" },
                new JsonObject { ["type"] = "input_video", ["video_url"] = "data:video/mp4;base64,AAAA" })
        };

        Said(For(ReadRequest(User(ReadDemand), Call(), Output(), clips))).ShouldBe("SEEN1 watched 1");
        Said(For(ReadRequest(User(ReadDemand), Call(), Output()))).ShouldBe("SEEN1");
    }

    [Fact]
    public void AfterARecordingRead_TheWordAskedFor_SaysTheRecordingsHeard()
    {
        var clips = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "input_text", ["text"] = "[The recording you read from /vault/clips/note.mp3 (seconds 0 to 3):]" },
                new JsonObject { ["type"] = "input_audio", ["input_audio"] = new JsonObject { ["data"] = "AAAA", ["format"] = "mp3" } })
        };

        Said(For(ReadRequest(User(ReadDemand), Call(), Output(), clips))).ShouldBe("SEEN1 heard 1");
    }

    [Fact]
    public void AfterAPdfRead_TheWordAskedFor_SaysTheDocumentsRead()
    {
        var documents = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "input_text", ["text"] = "[The document you read from /vault/papers/lease.pdf (2 pages):]" },
                new JsonObject
                {
                    ["type"] = "input_file", ["filename"] = "lease.pdf", ["file_data"] = "data:application/pdf;base64,JVBERi0="
                })
        };

        Said(For(ReadRequest(User(ReadDemand), Call(), Output(), documents))).ShouldBe("SEEN1 read 1");
    }

    // The chat keys a streamed message by its id, so no two replies may share one.
    [Fact]
    public void EveryReply_StreamsUnderIdsOfItsOwn()
    {
        var request = Request(User("Hello"));

        var first = FakeResponsesWire.Stream(For(request));
        var second = FakeResponsesWire.Stream(For(request));

        MessageIds(first).ShouldHaveSingleItem();
        MessageIds(first).ShouldNotBe(MessageIds(second));
    }

    private static IReadOnlyList<string> MessageIds(string sse) =>
    [
        .. System.Text.RegularExpressions.Regex.Matches(sse, "\"(?:id|item_id)\":\"(msg_[^\"]+)\"")
            .Select(m => m.Groups[1].Value)
            .Distinct()
    ];
}