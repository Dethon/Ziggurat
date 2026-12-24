using Domain.Monitor;

namespace McpChannelVoice.Services;

// The agent's refusals as a satellite says them: each of RefusalAnswers in a Spanish sentence of
// voice's own, since the agent's English prose spoken by the Spanish voice is noise. Anything else an
// error reply carries is still spoken as the error it is.
public static class SpokenRefusals
{
    private static readonly Dictionary<string, string> _spoken = new(StringComparer.Ordinal)
    {
        [RefusalAnswers.Suspended] =
            "Tu hogar está suspendido, así que su asistente no contesta hasta que quien lleva el servicio lo reactive.",
        [RefusalAnswers.NotVerified] = "No pude comprobar que esto lo dijeras tú, así que no lo he contestado.",
        [RefusalAnswers.Disabled] =
            "Tu cuenta en este hogar está desactivada, así que no lo he contestado. Pregunta a quien administra el hogar.",
        [RefusalAnswers.Unchecked] =
            "Ahora mismo no pude comprobar si tu hogar me deja contestar. Inténtalo otra vez en un momento.",
        [RefusalAnswers.WithoutKey] =
            "Tu hogar no tiene clave de OpenRouter, así que su asistente todavía no puede contestar. Pide a quien lo administra que añada una.",
        [RefusalAnswers.NoVoiceAgent] =
            "Tu hogar todavía no tiene un agente de voz, así que aquí no contesta nadie. "
            + "Quien administra el hogar puede elegir uno en la página de agentes, o añadir uno con la plantilla Nabu.",
        [RefusalAnswers.KeyRefused] =
            "OpenRouter rechazó la clave de tu hogar, así que su asistente no pudo contestar. "
            + "Quien administra el hogar puede cambiarla en la página de claves.",
        [RefusalAnswers.OutOfCredit] =
            "La cuenta de OpenRouter de tu hogar se ha quedado sin crédito, así que su asistente no pudo contestar. "
            + "Quien administra el hogar puede añadir crédito en openrouter.ai.",
        [RefusalAnswers.PlanLimitReached] =
            "El plan de ChatGPT de tu hogar ha llegado a su límite de uso, así que su asistente no pudo contestar. "
            + "Prueba más tarde, o pide a quien administra el hogar que deje contestar a OpenRouter mientras tanto, en la página de claves.",
        [RefusalAnswers.PlanRefused] =
            "OpenAI rechazó el plan de ChatGPT de tu hogar, así que su asistente no pudo contestar. "
            + "Quien administra el hogar puede volver a conectarlo en la página de claves.",
        // Voice opens no Sugary turn; spoken for completeness, since every refusal has its sentence.
        [RefusalAnswers.SugaryOff] =
            "Sugary está desactivado en tu hogar, así que no se ha estimado nada. "
            + "Quien administra el hogar puede volver a activarlo en la página de funciones.",
        // Voice opens no app's ask either; spoken for the same completeness.
        [RefusalAnswers.AppsOff] =
            "Las aplicaciones no están activadas en tu hogar, así que esta aplicación no pudo preguntar a su asistente. "
            + "Quien lleva el servicio puede activarlas.",
        [RefusalAnswers.SetupFailed] =
            "Algo falló al preparar al asistente, así que no lo he contestado. Vuelve a decírmelo en un momento."
    };

    public static bool TryRender(string refusal, out string spoken) =>
        _spoken.TryGetValue(refusal.Trim(), out spoken!);
}