using System.ClientModel.Primitives;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs.Channel;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Infrastructure.Agents.ChatClients;

// A clip goes on the Responses wire as OpenRouter's `input_video` part, its bytes a data URL. The
// adapter has no video part of its own and drops a video DataContent without a word, so each one is
// handed over as the raw part instead, which the adapter passes through untouched. Done last, on the
// copy that is sent and thrown away: hydration and truncation keep seeing an ordinary DataContent.
//
// A clip of a video the model read cannot stay in the tool result that answered the read: OpenRouter
// refuses an `input_video` in a function call output and drops a video `input_file` there without a
// word (probed 2026-12-05). So it goes in one user-role message straight after the round's tool
// results, each clip after the line naming it, and the result says where it went. After the whole
// round, never between two outputs: a provider answers a round's calls together. Last, after
// truncation, so the message is never "the person's last message" to anything that asks.
internal static class VideoInputParts
{
    private const string MovedNote = "[The video is shown in the message after the tool results.]";

    public static IReadOnlyList<ChatMessage> AsSent(IReadOnlyList<ChatMessage> messages)
    {
        if (!messages.Any(m => m.Contents.Any(IsVideo) || HoldsReadClip(m)))
        {
            return messages;
        }

        var sent = new List<ChatMessage>(messages.Count + 1);
        var clips = new List<DataContent>();
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.Tool && HoldsReadClip(message))
            {
                sent.Add(WithoutClips(message, clips));
                continue;
            }

            if (message.Role != ChatRole.Tool)
            {
                Flush(sent, clips);
            }

            sent.Add(AsSent(message));
        }

        Flush(sent, clips);
        return sent;
    }

    private static void Flush(List<ChatMessage> sent, List<DataContent> clips)
    {
        if (clips.Count == 0)
        {
            return;
        }

        sent.Add(new ChatMessage(ChatRole.User,
            [.. clips.SelectMany(clip => new[] { new TextContent($"[The video {ReadVideoClips.LabelOf(clip)}:]"), ToPart(clip) })]));
        clips.Clear();
    }

    private static bool HoldsReadClip(ChatMessage message) =>
        message.Contents.Any(c => c is FunctionResultContent { Result: IEnumerable<AIContent> parts } && parts.Any(ReadVideoClips.IsClip));

    private static ChatMessage WithoutClips(ChatMessage message, List<DataContent> clips)
    {
        var copy = message.Clone();
        copy.Contents = [.. message.Contents.Select(content =>
        {
            if (content is not FunctionResultContent { Result: IEnumerable<AIContent> parts } result || !parts.Any(ReadVideoClips.IsClip))
            {
                return content;
            }

            clips.AddRange(parts.Where(ReadVideoClips.IsClip).Cast<DataContent>());
            return new FunctionResultContent(result.CallId,
                parts.Select(p => ReadVideoClips.IsClip(p) ? new TextContent(MovedNote) : p).ToList());
        })];
        return copy;
    }

    private static ChatMessage AsSent(ChatMessage message)
    {
        if (!message.Contents.Any(IsVideo))
        {
            return message;
        }

        var copy = message.Clone();
        copy.Contents = [.. message.Contents.Select(c => IsVideo(c) ? ToPart((DataContent)c) : c)];
        return copy;
    }

    private static bool IsVideo(AIContent content) =>
        content is DataContent data && AttachmentKinds.IsVideo(data.MediaType);

    private static AIContent ToPart(DataContent clip)
    {
        var json = new JsonObject
        {
            ["type"] = "input_video",
            ["video_url"] = clip.Uri
        };
        return new AIContent
        {
            RawRepresentation = ModelReaderWriter.Read<ResponseContentPart>(BinaryData.FromString(json.ToJsonString()))
        };
    }
}