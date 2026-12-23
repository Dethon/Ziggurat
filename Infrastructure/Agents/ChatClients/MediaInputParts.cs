using System.ClientModel.Primitives;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs.Channel;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Infrastructure.Agents.ChatClients;

// A clip goes on the Responses wire as OpenRouter's `input_video` part, its bytes a data URL, and a
// recording as `input_audio` (base64 and format, the shape probed 2026-12-05); a PDF the model read as the
// adapter's own `input_file`. The adapter has neither
// part of its own and drops such a DataContent without a word, so each one is handed over as the raw
// part instead, which the adapter passes through untouched. Done last, on the
// copy that is sent and thrown away: hydration and truncation keep seeing an ordinary DataContent.
//
// A clip of a video or recording the model read cannot stay in the tool result that answered the read:
// OpenRouter refuses an `input_video` or `input_audio` in a function call output, and drops a video
// `input_file` there without a word, as Gemini does a PDF (probed 2026-12-05). So it goes in one user-role message straight after the round's tool
// results, each clip after the line naming it, and the result says where it went. After the whole
// round, never between two outputs: a provider answers a round's calls together. Last, after
// truncation, so the message is never "the person's last message" to anything that asks.
internal static class MediaInputParts
{

    public static IReadOnlyList<ChatMessage> AsSent(IReadOnlyList<ChatMessage> messages)
    {
        if (!messages.Any(m => m.Contents.Any(IsClip) || HoldsReadClip(m)))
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
            [.. clips.SelectMany(clip => new[] { new TextContent($"[The {ReadClips.NounOf(clip)} {ReadClips.LabelOf(clip)}:]"), ToPart(clip) })]));
        clips.Clear();
    }

    private static bool HoldsReadClip(ChatMessage message) =>
        message.Contents.Any(c => c is FunctionResultContent { Result: IEnumerable<AIContent> parts } && parts.Any(ReadClips.IsClip));

    private static ChatMessage WithoutClips(ChatMessage message, List<DataContent> clips)
    {
        var copy = message.Clone();
        copy.Contents = [.. message.Contents.Select(content =>
        {
            if (content is not FunctionResultContent { Result: IEnumerable<AIContent> parts } result || !parts.Any(ReadClips.IsClip))
            {
                return content;
            }

            clips.AddRange(parts.Where(ReadClips.IsClip).Cast<DataContent>());
            return new FunctionResultContent(result.CallId,
                parts.Select(p => ReadClips.IsClip(p) ? new TextContent(MovedNote((DataContent)p)) : p).ToList());
        })];
        return copy;
    }

    private static ChatMessage AsSent(ChatMessage message)
    {
        if (!message.Contents.Any(IsClip))
        {
            return message;
        }

        var copy = message.Clone();
        copy.Contents = [.. message.Contents.Select(c => IsClip(c) ? ToPart((DataContent)c) : c)];
        return copy;
    }

    // A clip outside any tool result: a video a person sent, or a recording somebody is asked to listen to.
    private static bool IsClip(AIContent content) =>
        content is DataContent data
        && (AttachmentKinds.IsVideo(data.MediaType) || (ReadClips.IsClip(data) && ReadClips.IsRecording(data)));

    private static string MovedNote(DataContent clip) =>
        ReadClips.IsDocument(clip) ? "[The document is in the message after the tool results.]"
        : ReadClips.IsRecording(clip) ? "[The recording is played in the message after the tool results.]"
        : "[The video is shown in the message after the tool results.]";

    private static AIContent ToPart(DataContent clip)
    {
        // The adapter's own `input_file`, with the file name, is the shape a PDF was read in.
        if (ReadClips.IsDocument(clip))
        {
            return new DataContent(clip.Data, clip.MediaType) { Name = clip.Name };
        }

        var json = ReadClips.IsRecording(clip)
            ? new JsonObject
            {
                ["type"] = "input_audio",
                ["input_audio"] = new JsonObject
                {
                    ["data"] = Convert.ToBase64String(clip.Data.Span),
                    ["format"] = "mp3"
                }
            }
            : new JsonObject
            {
                ["type"] = "input_video",
                ["video_url"] = clip.Uri
            };
        var part = ModelReaderWriter.Read<ResponseContentPart>(BinaryData.FromString(json.ToJsonString()))!;
        // The library knows an audio part by OpenAI's own fields, and writes those it read none of as null.
#pragma warning disable SCME0001 // the only way to say a field is not to be written
        part.Patch.Remove("$.data"u8);
        part.Patch.Remove("$.format"u8);
#pragma warning restore SCME0001
        return new AIContent { RawRepresentation = part };
    }
}