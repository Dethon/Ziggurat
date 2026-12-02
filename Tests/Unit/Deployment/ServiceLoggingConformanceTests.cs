using System.Text.Json.Nodes;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.Deployment;

// ASP.NET Core says, at Information, every request a host serves: the chat client's host wrote some
// seventy thousand lines in under a minute of the E2E run, four for each file of an app every page loads,
// each one a write the daemon makes for the container. Every service image keeps the framework to what may
// be wrong, as most already did; its own categories keep their level.
public class ServiceLoggingConformanceTests
{
    private static readonly string[] _quiet = ["Warning", "Error", "Critical", "None"];

    [Fact]
    public void EveryServiceImage_KeepsAspNetCoreToWarnings()
    {
        var root = TestHelpers.FindSolutionRoot();
        var loud = Directory.EnumerateDirectories(root)
            .Where(dir => File.Exists(Path.Combine(dir, "Dockerfile")) && File.Exists(Path.Combine(dir, "appsettings.json")))
            .Where(dir => !Quiet(Path.Combine(dir, "appsettings.json")))
            .Select(Path.GetFileName)
            .Order()
            .ToList();

        loud.ShouldBeEmpty("Logging:LogLevel:Microsoft.AspNetCore (or Default) at Warning in each one's appsettings.json");
    }

    private static bool Quiet(string appsettings)
    {
        var levels = JsonNode.Parse(File.ReadAllText(appsettings).TrimStart('﻿'))?["Logging"]?["LogLevel"];
        var level = levels?["Microsoft.AspNetCore"]?.GetValue<string>() ?? levels?["Default"]?.GetValue<string>();
        return level is not null && _quiet.Contains(level);
    }
}