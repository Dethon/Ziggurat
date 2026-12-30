using System.Security.Cryptography;
using System.Text;
using Domain.DTOs.Channel;

namespace Domain.Apps;

// What names a conversation's working copy of a built app, in its preview's hostname and to another conversation. The
// same for every copy the conversation ever has, so its preview's address stays.
public static class WorkingCopyName
{
    // What a DNS label has left beside the longest slug, the id and what says it is a preview.
    public const int Length = 7;

    // Letters no commit's hash has: a copy's name is never read as one, nor a commit as a copy.
    private const string FirstLetters = "ghijklmnopqrstuvwxyz";
    private const string Letters = "abcdefghijklmnopqrstuvwxyz0123456789";

    public static string Of(ConversationRef conversation)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{conversation.AgentId}\n{conversation.ConversationId}"));
        return string.Create(Length, hash, (name, bytes) =>
        {
            for (var at = 0; at < name.Length; at++)
            {
                var letters = at == 0 ? FirstLetters : Letters;
                name[at] = letters[BitConverter.ToUInt16(bytes, at * 2) % letters.Length];
            }
        });
    }

    public static bool IsValid(string text) =>
        text.Length == Length && FirstLetters.Contains(text[0]) && text.All(Letters.Contains);
}