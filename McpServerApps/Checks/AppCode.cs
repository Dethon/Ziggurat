using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using McpServerApps.Vfs;

namespace McpServerApps.Checks;

// What an app's checks run on: each file of its tree by what it holds (AppRepository.TreeFilesAsync, FilesOfAsync),
// but for the checks themselves, each answered for by its own source (CheckPasses), and the notes at its top, which
// an agent writes once the work is done.
public sealed record AppCode(IReadOnlyDictionary<string, string> Files)
{
    private const string Notes = "README.md";

    [JsonIgnore]
    public string Fingerprint { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Concat(Files.OrderBy(file => file.Key, StringComparer.Ordinal).Select(file => $"{file.Value} {file.Key}\0")))));

    public static AppCode Of(IReadOnlyDictionary<string, string> tree) =>
        new(tree.Where(file => file.Key != Notes && !file.Key.StartsWith($"{AppActions.AssertionsDirectory}/", StringComparison.Ordinal))
            .ToDictionary(StringComparer.Ordinal));

    // The files written, changed or gone since that code.
    public IReadOnlyList<string> ChangedSince(AppCode before) =>
    [
        .. Files.Keys.Union(before.Files.Keys)
            .Where(path => Files.GetValueOrDefault(path) != before.Files.GetValueOrDefault(path))
            .Order(StringComparer.Ordinal)
    ];
}