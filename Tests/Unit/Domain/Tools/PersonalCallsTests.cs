using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Tools;
using Infrastructure.Agents;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools;

public class PersonalCallsTests
{
    private readonly VirtualFileSystemRegistry _registry = new();

    public PersonalCallsTests()
    {
        _registry.Mount(new FileSystemMount("mail", "/mail", "d") { IsPersonal = true }, Mock.Of<IFileSystemBackend>());
        _registry.Mount(new FileSystemMount("vault", "/vault", "d"), Mock.Of<IFileSystemBackend>());
    }

    [Theory]
    [InlineData("""{ "path": "/mail/outlook/folders/Inbox/~k1" }""", true)]
    [InlineData("""{ "sourcePath": "/mail/outlook", "destinationPath": "/vault/x" }""", true)]
    [InlineData("""{ "fields": [ { "files": ["/vault/a", "/mail/outlook/a.pdf"] } ] }""", true)]
    [InlineData("""{ "path": "/vault/mail/note.md", "depth": 3, "all": true, "none": null }""", false)]
    [InlineData("""{ "path": "/mailbox" }""", false)]
    [InlineData("""{ "query": "what is in /mail" }""", false)]
    [InlineData("""{}""", false)]
    public void ACall_IsPersonal_WhereItNamesAPathOfAPersonalMount(string arguments, bool personal)
    {
        var tool = PersonalCalls.Carried(AIFunctionFactory.Create(() => "ok", "tool"), _registry);

        // As the model wrote them, and as a caller in this process hands them over.
        PersonalCalls.Of(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments)!).ShouldBe(personal);
        PersonalCalls.Of(AIFunctionFactory.Create(() => "ok", "tool"), new Dictionary<string, object?> { ["path"] = "/mail" })
            .ShouldBeFalse();
    }

    [Fact]
    public void AnArgumentHandedOverAsAnObject_IsReadToo()
    {
        var tool = PersonalCalls.Carried(AIFunctionFactory.Create(() => "ok", "tool"), _registry);

        PersonalCalls.Of(tool, new Dictionary<string, object?> { ["files"] = new[] { "/vault/a", "/mail/b" } }).ShouldBeTrue();
        PersonalCalls.Of(tool, new Dictionary<string, object?> { ["file"] = "/vault/a" }).ShouldBeFalse();
    }
}