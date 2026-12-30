using System.Text.RegularExpressions;
using Domain.Tools.FileSystem;
using Shouldly;
using Tests.Eval.Harness;

namespace Tests.Unit.Domain.Tools.FileSystem;

// A visual sits inside WebChat, so what the two both colour is one colour: the stylesheet is kept in the page
// and cannot read WebChat's own.
public partial class VisualStylesheetTests
{
    private static readonly (string Ours, string WebChats)[] _shared =
    [
        ("--text", "--text-primary"), ("--text-soft", "--text-secondary"), ("--surface", "--bg-secondary"),
        ("--line", "--border-color"), ("--accent", "--accent"),
        ("--good", "--success"), ("--warn", "--warning"), ("--bad", "--error")
    ];

    [Theory]
    [InlineData(":root {", ":root {")]
    [InlineData(":root[data-theme=\"dark\"] {", "[data-theme=\"dark\"] {")]
    public void WhatItSharesWithWebChat_IsWebChatsColour_InBothThemes(string ours, string webChats)
    {
        var css = File.ReadAllText(Path.Combine(RepositoryRoot.Path, "WebChat.Client", "wwwroot", "css", "theme.css"));
        var (visual, chat) = (Block(VisualStylesheet.Css, ours), Block(css, webChats));

        _shared.Select(pair => visual[pair.Ours]).ShouldBe(_shared.Select(pair => chat[pair.WebChats]));
    }

    // Dark by the device's own setting where nobody says, and by what the page around it says where somebody
    // does: the same colours, written twice because a media query cannot share a rule.
    [Fact]
    public void TheDevicesDark_IsTheChatsDark_AndEveryColourHasBoth()
    {
        var light = Block(VisualStylesheet.Css, ":root {");
        var dark = Block(VisualStylesheet.Css, ":root[data-theme=\"dark\"] {");

        Block(VisualStylesheet.Css, ":root:not([data-theme]) {").ShouldBe(dark);
        dark.Keys.ShouldBe(light.Keys);
        Enumerable.Range(1, 8).Select(n => $"--series-{n}").ShouldBeSubsetOf(light.Keys);
    }

    // The one place an author learns the names. One it is told that no page has draws in black, and one it is not
    // told is a colour the chat's theme does not reach.
    [Fact]
    public void TheNamesAnAuthorIsTold_AreTheStylesheets()
    {
        var told = Name.Matches(VfsFileShowTool.ToolDescription).Select(m => m.Value).ToHashSet();

        told.ShouldBe(
            Block(VisualStylesheet.Css, ":root {").Keys.Where(name => !Regex.IsMatch(name, "^--series-[2-7]$")),
            ignoreOrder: true);
    }

    private static Dictionary<string, string> Block(string css, string selector)
    {
        var start = css.IndexOf(selector, StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0, selector);
        return Colour.Matches(css[start..css.IndexOf('}', start)])
            .ToDictionary(m => m.Groups["name"].Value, m => m.Groups["value"].Value);
    }

    [GeneratedRegex("(?<name>--[a-z0-9-]+):\\s*(?<value>#[0-9a-f]{6});")]
    private static partial Regex Colour { get; }

    [GeneratedRegex("--[a-z][a-z0-9-]*")]
    private static partial Regex Name { get; }
}