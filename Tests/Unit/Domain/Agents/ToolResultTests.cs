using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.FileSystem;
using Domain.Tools.Web;
using Infrastructure.Utils;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Agents;

// What a tool answered, asked of the one module that knows: what it says, which pictures, clips and sounds it
// shows the model, and the key each rests under. Every answer is asked twice, as its turn holds it and as the
// history hands it back.
public class ToolResultTests
{
    private const string CallId = "call-7";
    private static readonly byte[] _bytes = [9, 8, 7, 6];

    private static FunctionResultContent Kept(object? answer) =>
        JsonSerializer.Deserialize<FunctionResultContent>(
            JsonSerializer.Serialize(new FunctionResultContent(CallId, answer), ConversationJson.Options), ConversationJson.Options)!;

    // The answer read live, once what it reads as kept is seen to be the same.
    private static ToolResult Read(object? answer)
    {
        var live = ToolResult.Of(new FunctionResultContent(CallId, answer));
        var kept = ToolResult.Of(Kept(answer));
        kept.Text.ShouldBe(live.Text);
        kept.Json?.ToJsonString().ShouldBe(live.Json?.ToJsonString());
        kept.Shown.Select(s => s with { Window = null }).ShouldBe(live.Shown.Select(s => s with { Window = null }));
        kept.ForThePerson.ShouldBe(live.ForThePerson);
        kept.Failure.ShouldBe(live.Failure);
        return live;
    }

    private static JsonElement Own(object envelope) => JsonSerializer.SerializeToElement(envelope, FsResultContract.SerializerOptions);

    private static string PageEnvelope(string label, bool shown = true, bool? screenshot = null) =>
        FsResultContract.ToNode(new PageImageResult
        {
            ImageRef = "i-1", Label = label, MediaType = "image/jpeg", SizeBytes = 4, Shown = shown, Screenshot = screenshot
        }).ToJsonString();

    // A server that writes half of a character (Python's json does, of a string cut through an emoji) still says
    // what it says: the half is what is lost, not the answer.
    [Fact]
    public void HalfOfACharacter_IsReplacedInTheJsonItsWordsAre()
    {
        var read = Read("""{"ok":false,"errorCode":"not_found","message":"cut \ud83d","\ude00":1}""");

        read.Failure.ShouldBe(new ToolFailure("not_found", "cut \uFFFD", Hinted: false));
        read.Json!.ToJsonString().ShouldNotContain("ud83d");
    }

    [Fact]
    public void WhatItSays_IsItsWords_WhateverShapeTheyCameIn()
    {
        Read("plain \"words\"").Text.ShouldBe("plain \"words\"");
        Read(new TextContent("one block")).Text.ShouldBe("one block");
        Read(new List<AIContent> { new TextContent("one"), new TextContent("two") }).Text.ShouldBe("one\n\ntwo");
        Read(JsonSerializer.SerializeToElement("a skill's body")).Text.ShouldBe("a skill's body");
        Read(new JsonObject { ["ok"] = true }).Text.ShouldBe("""{"ok":true}""");
        Read(null).Text.ShouldBe("");
    }

    // Named by its type, never its bytes.
    [Fact]
    public void WhatItSays_OfAPictureStillInIt_IsItsType()
    {
        var read = Read(new List<AIContent> { new TextContent("shot taken"), new DataContent(new byte[2048], "image/png") });

        read.Text.ShouldBe("shot taken\n\n[image/png]");
        read.Shown.ShouldBeEmpty();
    }

    [Fact]
    public void ItsJson_IsTheJsonItIsOrItsWordsAre_AndNothingOfOtherWords()
    {
        Read(Own(new { total = 2 })).Json!["total"]!.GetValue<int>().ShouldBe(2);
        Read("""{"total":2}""").Json!["total"]!.GetValue<int>().ShouldBe(2);
        Read(new TextContent("""[1,2]""")).Json!.AsArray().Count.ShouldBe(2);
        Read("[Loaded] a skill").Json.ShouldBeNull();
        Read(null).Json.ShouldBeNull();
    }

    // Read as an object, one with a field twice throws at whoever looks into it.
    [Fact]
    public void WordsThatNameAFieldTwice_AreWords()
    {
        const string twice = """{"a":1,"a":2}""";

        Read(twice).Json.ShouldBeNull();
        Read(twice).Shown.ShouldBeEmpty();
        ToolSteps.Result(new FunctionResultContent(CallId, twice)).Result.ShouldBe(twice);
    }

    // A server's refusal reaches here as the protocol's result in JSON, with its words, an envelope or not, inside.
    [Theory]
    [InlineData("the agent's own tool")]
    [InlineData("a node")]
    [InlineData("a server's")]
    [InlineData("a server's, with a body")]
    public void AFailedCall_IsSaidByItsEnvelope_WhoeverAnsweredIt(string shape)
    {
        const string envelope = """{"ok":false,"errorCode":"not_found","message":"No such file","retryable":false,"hint":"Look at b.md"}""";

        var read = Read(shape switch
        {
            "the agent's own tool" => JsonSerializer.Deserialize<JsonElement>(envelope),
            "a node" => JsonNode.Parse(envelope),
            "a server's" => Refused(envelope),
            _ => Refused(envelope, "what was there")
        });

        read.Failure.ShouldBe(new ToolFailure("not_found", "No such file", Hinted: true));
        read.Text.ShouldStartWith("""{"ok":false""");
    }

    [Fact]
    public void AServersRefusalInItsOwnWords_IsThoseWords()
    {
        var read = Read(Refused("no \"such\" page", "try later"));

        read.Text.ShouldBe("no \"such\" page\n\ntry later");
        read.Json.ShouldBeNull();
        read.Failure.ShouldBe(new ToolFailure(null, read.Text, Hinted: false));
    }

    // It goes to the model as the JSON it came in, so a picture it announces is none that can be put back into it.
    [Fact]
    public void ARefusal_ShowsNothing() => Read(Refused(PageEnvelope("A photo"))).Shown.ShouldBeEmpty();

    [Fact]
    public void AnAnswer_IsNoFailure()
    {
        Read("no such file").Failure.ShouldBeNull();
        Read(Own(new { ok = true })).Failure.ShouldBeNull();
        Read(null).Failure.ShouldBeNull();
    }

    private static JsonElement Refused(params string[] words) => JsonSerializer.SerializeToElement(
        new CallToolResult { IsError = true, Content = [.. words.Select(text => new TextContentBlock { Text = text })] }, McpJsonUtilities.DefaultOptions);

    [Fact]
    public void AFileReadOffAMount_IsOneThing_UnderItsCallAlone()
    {
        var read = Read(Own(new FsImageReadResult { FilePath = "/vault/año.png", MediaType = "image/png", SizeBytes = 12, Shown = true }));

        var picture = read.Shown.ShouldHaveSingleItem();
        (picture.Origin, picture.Name, picture.SizeBytes, picture.MediaType).ShouldBe((ReadImageOrigin.Mount, "/vault/año.png", 12, "image/png"));
        picture.Keys.ShouldBe([CallId]);
        Read(Own(new FsImageReadResult { FilePath = "/a.png", MediaType = "image/png", Shown = false, Note = "too large" })).Shown.ShouldBeEmpty();
    }

    [Fact]
    public void AVideo_RestsAsItsClipItsStillsAndItsSound_AndAPdfOrARecordingAsOneFile()
    {
        var video = Read(Own(new FsVideoReadResult
        {
            FilePath = "/v/party.mov", MediaType = "video/quicktime", FromSeconds = 0, ToSeconds = 9, Shown = true,
            Stills = 2, StillBytes = 800, StillSeconds = [1, 5], SoundBytes = 90
        })).Shown.ShouldHaveSingleItem();
        video.Origin.ShouldBe(ReadImageOrigin.Video);
        video.StillsAlone.ShouldBeTrue();
        video.Keys.ShouldBe([CallId, $"{CallId}#0", $"{CallId}#1", $"{CallId}#sound"]);
        video.Window!.StillSeconds.ShouldBe([1, 5]);

        var pdf = Read(Own(new FsDocumentReadResult { FilePath = "/v/a.pdf", MediaType = "application/pdf", SizeBytes = 5, Pages = 3, Shown = true })).Shown.ShouldHaveSingleItem();
        (pdf.Origin, pdf.Pages).ShouldBe((ReadImageOrigin.Document, 3));
        pdf.Keys.ShouldBe([CallId]);

        var recording = Read(Own(new FsAudioReadResult
        {
            FilePath = "/v/a.ogg", MediaType = "audio/ogg", FromSeconds = 0, ToSeconds = 9, Shown = true, ClipBytes = 7
        })).Shown.ShouldHaveSingleItem();
        (recording.Origin, recording.SizeBytes).ShouldBe((ReadImageOrigin.Audio, 7));
        recording.Keys.ShouldBe([CallId]);
    }

    [Fact]
    public void AFileForThePerson_IsNothingTheModelIsShown()
    {
        var file = new FsShownFileResult { FilePath = "/a.pdf", FileName = "a.pdf", MediaType = "application/pdf", SizeBytes = 9, ShownToPerson = true };

        var read = Read(Own(file));

        read.ForThePerson.ShouldBe(file);
        read.Shown.ShouldBeEmpty();
        Read(Own(file with { ShownToPerson = false })).ForThePerson.ShouldBeNull();
        Read("plain words").ForThePerson.ShouldBeNull();
    }

    // A server's words are no file the agent read, whatever they imitate: nothing rests under that call.
    [Fact]
    public void AServersWordsThatReadAsAFileRead_ShowNothing()
    {
        Read(Own(new FsImageReadResult { FilePath = "/a.png", MediaType = "image/png", Shown = true }).GetRawText()).Shown.ShouldBeEmpty();
    }

    // Taken out of the answer and found again in what is left of it: each picture under the key its envelope is
    // read by, and named by what the model asked for.
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void APagesPictures_AreFoundUnderTheKeysTheyWereTakenOutTo(int count)
    {
        var images = Enumerable.Range(1, count)
            .Select(i => new ViewedImage($"i-{i}", "image/jpeg", [1, 2, (byte)i], JsonNode.Parse(PageEnvelope($"Picture {i}"))!))
            .ToList();

        var (answer, pictures) = Taken(FromServer(ToolResponse.Create(FsResultContract.ToNode(new { status = "success", imageCount = count }), images)));

        answer.ShouldBeOfType<string>();
        pictures.Select(p => (p.Key, p.Picture.VirtualPath, p.Picture.MediaType, Last: (int)p.Picture.Bytes[^1])).ShouldBe(
            Enumerable.Range(1, count).Select(i => ($"{CallId}#{i}", $"Picture {i}", "image/jpeg", i)));
        KeysShown(answer).ShouldBe(pictures.Select(p => p.Key));
    }

    [Fact]
    public async Task AScreenshot_IsFoundAgain_AsAScreenshot()
    {
        var browser = new Mock<IWebBrowser>();
        browser.Setup(b => b.ScreenshotAsync(It.IsAny<ScreenshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScreenshotResult("s", ScreenshotStatus.Success, "https://example.com", "Example", "image/jpeg", [1, 2, 3])
            { Screen = 1, Screens = 2 });
        var shot = await new Screenshooter(browser.Object).ShootAsync();

        var (answer, pictures) = Taken(FromServer(ToolResponse.Create(shot.Envelope, [shot.Image!])));

        var read = Read(answer).Shown.ShouldHaveSingleItem();
        read.Origin.ShouldBe(ReadImageOrigin.Screenshot);
        read.Key.ShouldBe(pictures.ShouldHaveSingleItem().Key);
    }

    private sealed class Screenshooter(IWebBrowser browser) : WebScreenshotTool(browser)
    {
        public Task<WebScreenshotToolResult> ShootAsync() => RunAsync("s", null, false, CancellationToken.None);
    }

    // A refusal is an envelope with no picture after it, and takes its number all the same.
    [Fact]
    public void ARefusedPictureAmongTheGood_KeepsItsNumber()
    {
        var (answer, pictures) = Taken(new AIContent[]
        {
            new TextContent("""{"status":"success","imageCount":2}"""),
            new TextContent(PageEnvelope("A refused picture", shown: false)),
            new TextContent(PageEnvelope("A good picture")),
            Picture()
        });

        pictures.ShouldHaveSingleItem().Key.ShouldBe($"{CallId}#2");
        KeysShown(answer).ShouldBe([$"{CallId}#2"]);
    }

    // A paragraph that begins as JSON takes a number wherever it stands: inside one of the server's blocks too.
    [Fact]
    public void APictureNothingAnnounced_IsAnnouncedInItsPlace_AfterWhateverTheServerSaid()
    {
        var (answer, pictures) = Taken(new AIContent[] { new TextContent("Some prose.\n\n{\"anything\": 1}"), Picture() });

        var (key, picture) = pictures.ShouldHaveSingleItem();
        key.ShouldBe($"{CallId}#1");
        picture.Bytes.ShouldBe(_bytes);
        KeysShown(answer).ShouldBe([key]);
        answer.ShouldBeOfType<string>().ShouldStartWith("Some prose.\n\n{\"anything\": 1}\n\n{\"imageRef\":\"(unlisted)\"");
    }

    [Fact]
    public void TwoPicturesAfterOneEnvelope_RestApart()
    {
        var (answer, pictures) = Taken(new AIContent[] { new TextContent(PageEnvelope("The only one announced")), Picture(), Picture() });

        pictures.Select(p => (p.Key, p.Picture.VirtualPath)).ShouldBe(
            [($"{CallId}#0", "The only one announced"), ($"{CallId}#1", "an image the tool returned")]);
        KeysShown(answer).ShouldBe(pictures.Select(p => p.Key));
    }

    // A server that answers with nothing but a picture: the client hands over a lone block as itself, in no list.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALonePicture_IsTakenOut(bool inAList)
    {
        var (answer, pictures) = Taken(inAList ? new AIContent[] { Picture() } : Picture());

        pictures.ShouldHaveSingleItem().Key.ShouldBe($"{CallId}#0");
        KeysShown(answer).ShouldBe([$"{CallId}#0"]);
        Read(answer).Text.ShouldStartWith("{\"imageRef\":\"(unlisted)\"");
    }

    // Beside a sound or anything else that is no words, a picture stays where it is: what is left would be no
    // text, nobody would find its key in it, and it would rest unseen until it expired.
    [Fact]
    public void APictureBesideASound_StaysInTheAnswer()
    {
        AIContent[] mixed = [new TextContent(PageEnvelope("A picture beside a sound")), Picture(), new DataContent(new byte[] { 2 }, "audio/wav")];

        var (answer, pictures) = ToolResult.WithoutPictures(CallId, mixed);

        answer.ShouldBeSameAs(mixed);
        pictures.ShouldBeEmpty();
        Read(answer).Shown.ShouldBeEmpty();
    }

    [Fact]
    public void SeveralBlocksOfWords_AreOneText_AndAnythingElseIsLeftAsItCame()
    {
        ToolResult.Joined(new AIContent[] { new TextContent("""{"status":"success"}"""), new TextContent("# Heading\n\nBody with \"quotes\".") })
            .ShouldBe("{\"status\":\"success\"}\n\n# Heading\n\nBody with \"quotes\".");

        var single = new TextContent("only block");
        ToolResult.Joined(single).ShouldBeSameAs(single);
        AIContent[] mixed = [new TextContent("text"), Picture()];
        ToolResult.Joined(mixed).ShouldBeSameAs(mixed);
    }

    private static DataContent Picture() => new(_bytes, "image/jpeg");

    // As the client hands the bridge what crossed the wire.
    private static object FromServer(CallToolResult result) =>
        JsonSerializer.Deserialize<CallToolResult>(JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions), McpJsonUtilities.DefaultOptions)!
            .Content.Select(block => block.ToAIContent()!).ToArray();

    // No bytes are left in what the history will hold.
    private static (object? Answer, IReadOnlyList<(string Key, ReadImage Picture)> Pictures) Taken(object? answer)
    {
        var taken = ToolResult.WithoutPictures(CallId, answer);
        (taken.Answer as IEnumerable<AIContent> ?? []).ShouldAllBe(part => part is TextContent);
        return taken;
    }

    private static IEnumerable<string> KeysShown(object? answer) => Read(answer).Shown.Select(s => s.Key);
}