using System.ComponentModel;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Judgments;
using Domain.Speech;
using Mcp.Hosting;
using McpChannelVoice.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpChannelVoice.McpTools;

[McpServerToolType]
public sealed class RequestApprovalTool
{
    [McpServerTool(Name = ChannelProtocol.RequestApprovalTool)]
    [Description("Request user approval via voice")]
    public static Task<string> McpRun(
        [Description("Satellite ID owning the conversation")] string conversationId,
        [Description("Whether to ask the user or just notify them")] ApprovalMode mode,
        [Description("Tool requests to approve")] IReadOnlyList<ToolApprovalRequest> requests,
        RequestContext<CallToolRequestParams> context,
        IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        // The asking turn, from the context the agent stamps on this hop: the reader hands it to
        // the judge's client, which sends nothing for the local box and bills the rest to it, and
        // whose question it is says whose spoken answer counts.
        var turn = context.Turn;
        return RunAsync(
            conversationId, mode, requests, JudgmentCaller.For(turn), services, cancellationToken,
            Principal.Of(turn)?.Account);
    }

    // Being called off is how a prompt still waiting learns its question was answered elsewhere —
    // on Telegram, in the chat client — so it stops asking: the token ends the spoken prompt and
    // the open microphone alike, and nothing more is said.
    public static async Task<string> RunAsync(
        string conversationId,
        ApprovalMode mode,
        IReadOnlyList<ToolApprovalRequest> requests,
        JudgmentCaller caller,
        IServiceProvider services,
        CancellationToken cancellationToken = default,
        Account? asker = null)
    {
        var p = new RequestApprovalParams
        {
            ConversationId = conversationId,
            Mode = mode,
            Requests = requests
        };

        var sessions = services.GetRequiredService<SatelliteSessionRegistry>();
        var manager = services.GetRequiredService<VoiceConversationManager>();

        var satelliteId = manager.ResolveSatelliteId(p.ConversationId);
        var session = satelliteId is null ? null : sessions.Get(satelliteId);
        if (session is null)
        {
            // Nobody could be asked: no answer, which ends it unless its asker is offered it elsewhere.
            return p.Mode == ApprovalMode.Notify ? "notified" : ChannelProtocol.NoAnswer;
        }

        if (p.Mode == ApprovalMode.Notify)
        {
            // The tool name itself is never narrated. An acknowledgement the agent wrote before
            // this auto-approved call is the turn's preamble, and the preamble is the reply
            // speaker's to deliver — once per turn, under its own playback kind.
            services.GetRequiredService<ReplySpeaker>().SpeakPreamble(session, p.ConversationId);
            return "notified";
        }

        var questions = services.GetRequiredService<SpokenQuestion>();
        var reader = services.GetRequiredService<IApprovalReader>();
        var metrics = services.GetRequiredService<IMetricsPublisher>();

        var toolList = string.Join(", ", p.Requests.Select(r => r.ToolName.Split("__").Last()));
        var prompt = $"¿Apruebas {toolList}? Di sí o no.";

        // Why the exec screen asked, spoken once before the question and never folded into it: the
        // reader is handed the question alone, because that is the prompt its probe measured, and
        // the re-ask repeats the question rather than the reason.
        var reason = ScreenReason(p.Requests);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var spoken = attempt == 1 && reason is not null ? $"{reason} {prompt}" : prompt;
            // Spanish around English tool names, as many as the agent asks about: stated, so the
            // question never goes to the English voice.
            var answer = await questions.AskAsync(session, spoken, "es", asker, cancellationToken);
            if (answer is SpokenAnswer.Unheard)
            {
                return ChannelProtocol.NoAnswer;
            }

            // An answer that is not the asker's is never read: the question is put again, as it is for
            // one not understood. Silence is read as the empty answer it is.
            var response = answer is SpokenAnswer.AnotherVoice
                ? ApprovalResponse.Ambiguous
                : await readAsync(answer is SpokenAnswer.Heard heard ? heard.Text : string.Empty);
            switch (response)
            {
                case ApprovalResponse.Approved:
                    return "approved";
                case ApprovalResponse.Declined:
                    return "rejected";
            }

            prompt = $"No entendí. ¿Apruebas {toolList}? Di sí o no.";
        }

        return "rejected";

        // Read for what it means, against the prompt as it was spoken: the re-ask's wording is the
        // prompt the person is answering.
        async Task<ApprovalResponse> readAsync(string said)
        {
            var reading = await reader.ReadAsync(prompt, said, caller, cancellationToken);
            metrics.Publish(new VoiceEvent
            {
                Metric = VoiceMetric.ApprovalResolved,
                Outcome = reading.Response.ToString(),
                DecidedBy = ApprovalDeciders.Of(reading.DecidedBy),
                ApprovedProbability = reading.Approved,
                DeclinedProbability = reading.Declined,
                DurationMs = (long)reading.Latency.TotalMilliseconds,
                ConversationId = p.ConversationId
            }.About(session));
            return reading.Response;
        }
    }

    // One short sentence, for the first reason the screen gave: a spoken prompt is waited on in
    // silence, and the first code is the one that matters most.
    internal static string? ScreenReason(IReadOnlyList<ToolApprovalRequest> requests) =>
        requests.SelectMany(r => r.Screen ?? []).Select(code => code switch
            {
                ExecScreenCodes.NotRequested => "Esto no parece parte de lo que pediste.",
                ExecScreenCodes.Destructive => "Borraría o cambiaría algo que ya existe.",
                ExecScreenCodes.SendsOut => "Enviaría datos a un servidor.",
                ExecScreenCodes.RunsDownloaded => "Descargaría un programa y lo ejecutaría.",
                ExecScreenCodes.ReachesLan => "Entraría en aparatos de la red de casa.",
                ExecScreenCodes.Unjudged => "Se ejecuta en tu ordenador y no he podido comprobarlo.",
                ExecScreenCodes.AsPerson => "Entraría en esa web con tu cuenta.",
                _ => null
            })
            .FirstOrDefault(sentence => sentence is not null);
}