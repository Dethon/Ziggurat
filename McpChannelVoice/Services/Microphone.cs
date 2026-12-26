using Domain.DTOs.Voice;
using Infrastructure.Voice.Endpointing;
using McpChannelVoice.Services.WyomingProtocol;

namespace McpChannelVoice.Services;

// One satellite's microphone: being open, being closed, and what the open capture is hearing. It
// knows nothing about turns — a wake turn, a follow-up turn and a question the agent asks mid-turn
// each open one, and only the first two are turns. CaptureSession sits on top of this and adds the
// turn semantics; a caller that is not opening a turn holds this instead, and cannot anchor one.
//
// Every capture it opens ends exactly once, and whoever opened it can wait on that alone: heard to an
// end, closed, taken over by the next capture opened here, or lost because the satellite's link is gone
// or it stopped sending. A capture is timed by the audio it is fed, so one nothing feeds any more would
// never end of itself.
//
// Closing a capture and telling the room-noise memory what it measured are one act here, so a new
// listening path cannot do the first and forget the second. A capture that only reads would let the
// memory expire on a satellite used mostly for approvals.
public sealed class Microphone(string satelliteId, SilenceGateFactory gates, TimeProvider time)
{
    // How long without a frame says the satellite is not sending. One that streams sends every 80 ms or
    // so; this is past what a bad moment of the Wi-Fi holds back. A liveness backstop, so a constant.
    public static readonly TimeSpan FrameGap = TimeSpan.FromSeconds(5);

    private const long NotStreaming = long.MinValue;

    private readonly Lock _gate = new();
    private long _lastFrameAt = NotStreaming;
    private volatile UtteranceCapture? _capture;
    private bool _linkGone;

    // For a turn, which takes the microphone from whatever held it.
    public UtteranceCapture Open(
        SilenceGate gate, ChunkHistory? history = null, ICapturePauseListener? pauses = null)
    {
        var capture = new UtteranceCapture(gate, history, pauses);
        Attach(capture, takesOver: true);
        return capture;
    }

    // For a question asked in the middle of one, which takes it from nobody: a turn that lost its
    // microphone writes no ending, and the question has none to write, so the satellite would stream on
    // with nobody to stop it. Null where somebody is being listened to already.
    public UtteranceCapture? TryOpen(SilenceGate gate, ChunkHistory? history = null)
    {
        var capture = new UtteranceCapture(gate, history);
        return Attach(capture, takesOver: false) ? capture : null;
    }

    private bool Attach(UtteranceCapture capture, bool takesOver)
    {
        UtteranceCapture? replaced;
        bool linkGone;
        lock (_gate)
        {
            replaced = _capture;
            linkGone = _linkGone;
            if (replaced is not null && !takesOver)
            {
                return false;
            }

            _capture = capture;
        }

        replaced?.Abort();
        if (linkGone)
        {
            capture.Lose();
        }

        _ = LoseWhenFramesStopAsync(capture);
        return true;
    }

    // Counted from the opening where no frame came since: a wake opens its capture ahead of its audio.
    private async Task LoseWhenFramesStopAsync(UtteranceCapture capture)
    {
        var openedAt = time.GetTimestamp();
        while (!capture.Completed.IsCompleted)
        {
            var quiet = time.GetElapsedTime(Math.Max(openedAt, Volatile.Read(ref _lastFrameAt)));
            if (quiet >= FrameGap)
            {
                capture.Lose("frames_stopped");
                return;
            }

            try
            {
                await capture.Completed.WaitAsync(FrameGap - quiet, time);
            }
            catch (TimeoutException)
            {
                // Looked at again: a frame since then puts it off.
            }
        }
    }

    // Returns the gate statistics frozen at this instant. Feed keeps accepting frames until the
    // satellite is told the turn is over, so a later read would report a different tail.
    //
    // Detaching is by identity: only the capture being closed is unhooked, so a late close from one
    // that has already been replaced leaves the live capture receiving audio. The stats are the
    // closed capture's either way — they are read off the argument, not off whatever is attached.
    public CaptureStats Close(UtteranceCapture capture)
    {
        lock (_gate)
        {
            if (_capture == capture)
            {
                _capture = null;
            }
        }

        capture.Abort();
        var stats = capture.Stats;
        gates.RecordCaptureClose(satelliteId, stats);
        return stats;
    }

    // The satellite's link is gone, for good: a redial is a new session with a microphone of its own.
    // What is open is lost, and so is anything opened from here on.
    public void Disconnect()
    {
        UtteranceCapture? open;
        lock (_gate)
        {
            _linkGone = true;
            open = _capture;
        }

        Volatile.Write(ref _lastFrameAt, NotStreaming);

        open?.Lose();
    }

    // Whether the satellite is sending what it hears, listened to or not: from its wake until the hub
    // ends the conversation. One that is not would never send an answer. Read off the frames themselves,
    // because a foreign satellite may not say it stopped.
    public bool IsStreaming =>
        Volatile.Read(ref _lastFrameAt) is var last and not NotStreaming && time.GetElapsedTime(last) < FrameGap;

    // Whether somebody is being listened to.
    public bool IsOpen => _capture is not null;

    public void Feed(AudioChunk chunk)
    {
        Volatile.Write(ref _lastFrameAt, time.GetTimestamp());
        _capture?.Feed(chunk);
    }

    // The satellite ended its own stream.
    public void ForceEnd()
    {
        Volatile.Write(ref _lastFrameAt, NotStreaming);
        _capture?.ForceEnd();
    }

    // What the open capture has been hearing. Arbitration's Rule B asks this of a satellite that
    // did not claim the wake, to find out whether it heard the same utterance.
    public CaptureActivity? Activity =>
        _capture?.History is { } history
            ? new CaptureActivity(history.OpenedAt, history.Snapshot())
            : null;

    public bool TryAbort() => _capture?.Abort() ?? false;
}