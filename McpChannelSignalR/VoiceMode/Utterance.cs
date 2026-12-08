using Domain.DTOs.Voice;
using Domain.DTOs.WebChat;
using Infrastructure.Voice.Endpointing;

namespace McpChannelSignalR.VoiceMode;

// What one listen has heard so far, and the gate's word on whether it is over. Frames arrive cut
// wherever the socket cut them, so an odd byte is carried to the next rather than fed as half a
// sample.
public sealed class Utterance(SilenceGate gate)
{
    public static readonly AudioFormat Format = new()
    {
        SampleRateHz = VoiceModeEndpointPaths.ListenSampleRateHz,
        SampleWidthBytes = 2,
        Channels = 1
    };

    private readonly MemoryStream _pcm = new();
    private byte? _carried;

    public long SpeechMs => (long)gate.SpeechElapsed.TotalMilliseconds;

    public SilenceGate.Decision Feed(ReadOnlySpan<byte> frame)
    {
        var start = (int)_pcm.Length;
        if (_carried is { } carried)
        {
            _pcm.WriteByte(carried);
            _carried = null;
        }

        _pcm.Write(frame);
        if ((_pcm.Length - start) % 2 != 0)
        {
            _carried = _pcm.GetBuffer()[_pcm.Length - 1];
            _pcm.SetLength(_pcm.Length - 1);
        }

        var fed = _pcm.GetBuffer().AsSpan(start, (int)_pcm.Length - start);
        return fed.IsEmpty
            ? SilenceGate.Decision.Continue
            : gate.Process(fed, Format.SampleRateHz, Format.SampleWidthBytes, Format.Channels);
    }

    public ReadOnlySpan<byte> Pcm => _pcm.GetBuffer().AsSpan(0, (int)_pcm.Length);
}