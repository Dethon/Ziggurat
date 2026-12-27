using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.Tools;
using Domain.Tools.Text;
using Shouldly;

namespace Tests.Unit.Domain.Text;

public class TextEditToolTests : IDisposable
{
    private readonly string _testDir;
    private readonly TestableTextEditTool _tool;

    public TextEditToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"text-edit-tests-{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDir);
        _tool = new TestableTextEditTool(_testDir, [".md", ".txt"]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
        {
            Directory.Delete(_testDir, true);
        }
    }

    [Fact]
    public void Run_SingleEdit_ReplacesText()
    {
        var filePath = CreateTestFile("test.txt", "Hello World");

        var result = _tool.TestRun(filePath, [new TextEdit("World", "Universe")]);

        result["status"]!.ToString().ShouldBe("success");
        result["totalOccurrencesReplaced"]!.GetValue<int>().ShouldBe(1);
        result["edits"]!.AsArray().Count.ShouldBe(1);
        result["edits"]![0]!["occurrencesReplaced"]!.GetValue<int>().ShouldBe(1);
        File.ReadAllText(filePath).ShouldBe("Hello Universe");
    }

    [Fact]
    public void Run_MultipleOccurrences_ReplaceAllFalse_ReturnsInvalidArgument()
    {
        var filePath = CreateTestFile("test.txt", "foo bar foo baz foo");

        var message = _tool.TestRun(filePath, [new TextEdit("foo", "FOO")])
            .ShouldBeError(ToolError.Codes.InvalidArgument)["message"]!.GetValue<string>();
        message.ShouldContain("3 occurrences");
        message.ShouldContain("disambiguate");
        File.ReadAllText(filePath).ShouldBe("foo bar foo baz foo");
    }

    [Fact]
    public void Run_MultipleOccurrences_ReplaceAllTrue_ReplacesAll()
    {
        var filePath = CreateTestFile("test.txt", "foo bar foo baz foo");

        var result = _tool.TestRun(filePath, [new TextEdit("foo", "FOO", ReplaceAll: true)]);

        result["status"]!.ToString().ShouldBe("success");
        result["totalOccurrencesReplaced"]!.GetValue<int>().ShouldBe(3);
        File.ReadAllText(filePath).ShouldBe("FOO bar FOO baz FOO");
    }

    [Fact]
    public void Run_NotFound_ReturnsInvalidArgument()
    {
        var filePath = CreateTestFile("test.txt", "Hello World");

        _tool.TestRun(filePath, [new TextEdit("Missing", "X")])
            .ShouldBeError(ToolError.Codes.InvalidArgument)["message"]!.GetValue<string>()
            .ShouldContain("not found");
    }

    // In the hint and never the message: the message is kept with the call's metrics, which a deployment's
    // operator reads for every household, and what a file holds is that household's alone.
    [Fact]
    public void Run_AnOldStringAlmostThere_IsAnsweredWithTheFilesOwnText_InTheHintAlone()
    {
        var filePath = CreateTestFile("test.txt", "Hello   World\nbye");

        var error = _tool.TestRun(filePath, [new TextEdit("hello world", "X")]).ShouldBeError(ToolError.Codes.InvalidArgument);

        error["message"]!.GetValue<string>().ShouldBe("Text 'hello world' not found in file.");
        error["hint"]!.GetValue<string>().ShouldBe("The closest text is at line 1:\nHello   World");
    }

    // The lines are those of the text the failing edit was given, which the file never held.
    [Fact]
    public void Run_ALaterEditThatMisses_SaysItsLinesCountTheEditsBeforeIt()
    {
        var filePath = CreateTestFile("test.txt", "one\ntwo words");

        var error = _tool.TestRun(filePath, [new TextEdit("one", "one\nand a half"), new TextEdit("two  words", "X")])
            .ShouldBeError(ToolError.Codes.InvalidArgument);

        error["hint"]!.GetValue<string>().ShouldBe(
            "Counting the edits before it, none of them written, the closest text is at line 3:\ntwo words");
    }

    [Fact]
    public void Run_ReturnsAffectedLinesPerEdit()
    {
        var filePath = CreateTestFile("test.txt", "Line 1\nLine 2\nTarget\nLine 4");

        var result = _tool.TestRun(filePath, [new TextEdit("Target", "Replaced")]);

        result["edits"]![0]!["affectedLines"]!["start"]!.GetValue<int>().ShouldBe(3);
        result["edits"]![0]!["affectedLines"]!["end"]!.GetValue<int>().ShouldBe(3);
    }

    [Fact]
    public void Run_LaterEdit_CanMatchTextProducedByEarlierEdit()
    {
        var filePath = CreateTestFile("test.txt", "one");

        var result = _tool.TestRun(filePath,
        [
            new TextEdit("one", "two"),
            new TextEdit("two", "three")
        ]);

        result["totalOccurrencesReplaced"]!.GetValue<int>().ShouldBe(2);
        File.ReadAllText(filePath).ShouldBe("three");
    }

    [Fact]
    public void Run_MidSequenceFailure_FileUnchanged()
    {
        var filePath = CreateTestFile("test.txt", "alpha beta");
        var originalContent = File.ReadAllText(filePath);

        _tool.TestRun(filePath,
            [
                new TextEdit("alpha", "ALPHA"),
                new TextEdit("does-not-exist", "X"),
                new TextEdit("beta", "BETA")
            ]).ShouldBeError(ToolError.Codes.InvalidArgument);

        File.ReadAllText(filePath).ShouldBe(originalContent);
        File.Exists(filePath + ".tmp").ShouldBeFalse();
    }

    [Fact]
    public void Run_EmptyEditsArray_ReturnsInvalidArgument()
    {
        var filePath = CreateTestFile("test.txt", "content");

        _tool.TestRun(filePath, [])
            .ShouldBeError(ToolError.Codes.InvalidArgument)["message"]!.GetValue<string>()
            .ShouldContain("edits");
    }

    // Every place in a text holds an empty one, so looking for them all never ended and took the server's
    // memory. A model gets here by leaving oldString out (TextArg.CoerceEdits reads that as empty).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_AnEmptyOldString_IsRefused_AndLeavesTheFileAsItWas(bool replaceAll)
    {
        var filePath = CreateTestFile("test.txt", "content");

        _tool.TestRun(filePath, [new TextEdit("", "X", replaceAll)])
            .ShouldBeError(ToolError.Codes.InvalidArgument)["message"]!.GetValue<string>()
            .ShouldContain("oldString is empty");

        File.ReadAllText(filePath).ShouldBe("content");
    }

    [Fact]
    public void Run_TotalOccurrencesIsSumOfPerEditCounts()
    {
        var filePath = CreateTestFile("test.txt", "a a a b b");

        var result = _tool.TestRun(filePath,
        [
            new TextEdit("a", "A", ReplaceAll: true),
            new TextEdit("b", "B", ReplaceAll: true)
        ]);

        result["totalOccurrencesReplaced"]!.GetValue<int>().ShouldBe(5);
        result["edits"]![0]!["occurrencesReplaced"]!.GetValue<int>().ShouldBe(3);
        result["edits"]![1]!["occurrencesReplaced"]!.GetValue<int>().ShouldBe(2);
    }

    // An edit rewrites the whole file from the text it decoded, so binary anywhere in it would be written
    // back damaged: the whole of it is looked at, not its first bytes as a read does.
    [Fact]
    public void Run_AFileHoldingBinaryPastItsFirstBytes_IsRefused_AndLeftAsItWas()
    {
        var filePath = Path.Combine(_testDir, "mostly.txt");
        byte[] bytes = [.. Enumerable.Repeat((byte)'a', 40_000), .. "World"u8, 0, 0xFF, 0xFE, .. "tail"u8];
        File.WriteAllBytes(filePath, bytes);

        _tool.TestRun(filePath, [new TextEdit("World", "Universe")])
            .ShouldBeError(ToolError.Codes.InvalidArgument)["message"]!.GetValue<string>()
            .ShouldContain("not text");

        File.ReadAllBytes(filePath).ShouldBe(bytes);
    }

    // The one text tool that holds a file whole, twice over while it writes it.
    [Theory]
    [InlineData("huge.txt")]
    [InlineData("link.txt")]
    public void Run_AFileTooLargeToHoldWhole_IsRefused_AndLeftAsItWas(string asked)
    {
        var filePath = CreateTestFile("huge.txt", "Hello World");
        File.CreateSymbolicLink(Path.Combine(_testDir, "link.txt"), "huge.txt");
        using (var file = File.OpenWrite(filePath))
        {
            file.SetLength(TextEditTool.MaxEditBytes + 1);
        }

        _tool.TestRun(asked, [new TextEdit("World", "Universe")])
            .ShouldBeError(ToolError.Codes.InvalidArgument)["message"]!.GetValue<string>()
            .ShouldContain("too large");

        new FileInfo(filePath).Length.ShouldBe(TextEditTool.MaxEditBytes + 1);
    }

    [Fact]
    public void Run_OnAMountWithNoList_EditsAnyNameThatHoldsText()
    {
        var filePath = CreateTestFile("icon.svg", "<svg>World</svg>");

        new TestableTextEditTool(_testDir, null).TestRun(filePath, [new TextEdit("World", "Universe")]);

        File.ReadAllText(filePath).ShouldBe("<svg>Universe</svg>");
    }

    private string CreateTestFile(string name, string content)
    {
        var path = Path.Combine(_testDir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private class TestableTextEditTool(string vaultPath, string[]? allowedExtensions)
        : TextEditTool(vaultPath, allowedExtensions, Arriving.Aside)
    {
        public JsonNode TestRun(string filePath, IReadOnlyList<TextEdit> edits)
        {
            return RunAsync(filePath, edits, CancellationToken.None).GetAwaiter().GetResult().ToNode();
        }
    }
}