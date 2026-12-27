using McpServerApps.Serving;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// Every page of an app is given the client library's tags where the browser runs them before the app's own
// scripts: `|` is where they go. A tag inside a comment, a script or an attribute is no tag to a browser.
public class InjectedTagsTests
{
    [Theory]
    [InlineData("<!doctype html><html><head>|<title>A</title></head></html>")]
    [InlineData("<!DOCTYPE html>\n<HTML lang=\"en\">\n<HEAD>|\n<title>A</title></HEAD></HTML>")]
    [InlineData("<!doctype html><!-- the page's <head> is below --><html><head>|<title>A</title></head></html>")]
    [InlineData("<!-- <html><head> -->\n<!doctype html><html><!-- <head> --><head lang=\"en\">|</head></html>")]
    [InlineData("<!--><html><head>|</head></html>")]
    [InlineData("<!-- a --!><html><head>|</head><!-- b --></html>")]
    [InlineData("<html data-rule=\"a > b\"><head data-x='<head>'>|</head></html>")]
    [InlineData("<html lang = \"en\" data-rule=a\"b>|<script src=\"app.js\"></script></html>")]
    [InlineData("\uFEFF<?xml version=\"1.0\"?><!doctype html><html><head>|</head></html>")]
    // With no head of its own the browser opens one at the first thing that is not of the page's opening.
    [InlineData("<!doctype html><html>|<script>const page = '<head>';</script></html>")]
    [InlineData("<!doctype html><html>|<body><header>A</header></body></html>")]
    [InlineData("<!doctype html>|<title>A</title><script>/* <html><head> */</script>")]
    [InlineData("|<script src=\"app.js\"></script><!-- <head> -->")]
    [InlineData("|just words")]
    [InlineData("|<!-- never closed <head>")]
    [InlineData("|")]
    public void TheTags_GoWhereThePagesHeadBegins(string page) =>
        AppOriginFiles.Inject(page.Replace("|", "")).ShouldBe(page.Replace("|", AppOriginFiles.Tags));
}