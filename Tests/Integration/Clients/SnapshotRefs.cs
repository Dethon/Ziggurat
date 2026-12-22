using System.Text.RegularExpressions;
using Shouldly;

namespace Tests.Integration.Clients;

// Reading a snapshot the way its reader does: an element is found by the name it is listed under.
internal static class SnapshotRefs
{
    public static string RefOf(string? snapshot, string name) =>
        Regex.Match(snapshot ?? "", $@"""{Regex.Escape(name)}"" \[ref=(e-\d+)\]") is { Success: true } match
            ? match.Groups[1].Value
            : throw new ShouldAssertException($"no ref for \"{name}\" in:\n{snapshot}");
}