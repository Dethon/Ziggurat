using JetBrains.Annotations;

namespace Domain.DTOs.WebChat;

// What a person is told when a file cannot be attached. The composer refuses at pick time and the
// endpoint refuses on arrival, and the two must not disagree about the reason: a person who reads
// one wording in the composer and a different one from the server learns that the two checks are
// different rules, which they are not.
//
// No kind of file is refused: what the model cannot take as bytes is put in the sandbox and named
// to it, so only the size of a file and the count of a message's files are limits.
[PublicAPI]
public static class AttachmentRefusals
{
    public static string TooLarge(string fileName, long maxBytes) =>
        $"{fileName} is larger than the {maxBytes / (1024 * 1024)} MB limit.";

    public static string TooManyFiles(int maximum) =>
        $"A message takes at most {maximum} files.";

    // The composer applies the same rule before a byte moves; the endpoint applies it again on
    // arrival, because a ticket is all that stands between a public hostname and public disk.
    public static string? For(string fileName, long sizeBytes, AttachmentLimits limits) =>
        sizeBytes > limits.MaxBytesPerFile ? TooLarge(fileName, limits.MaxBytesPerFile) : null;
}