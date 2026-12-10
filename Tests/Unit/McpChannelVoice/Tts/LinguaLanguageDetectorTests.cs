using Infrastructure.Clients.Speech;
using McpChannelVoice.Services.Tts;
using Shouldly;

namespace Tests.Unit.McpChannelVoice.Tts;

// The real models, not a stub: what is pinned here is where the confidence bar sits against the
// sentences the voice server actually says.
public class LinguaLanguageDetectorTests
{
    private static readonly LinguaLanguageDetector _sut =
        new(["es", "en"], new OpenAiTtsConfig().VoiceLanguageConfidence);

    [Theory]
    [InlineData("I set a timer for 10 minutes.")]
    [InlineData("The alarm is armed.")]
    [InlineData("The weather in Madrid today is sunny with a high of 20 degrees.")]
    [InlineData("I've added milk to the shopping list.")]
    [InlineData("Tomorrow there's a meeting at 10 with the marketing team.")]
    [InlineData("Turning on the living room lights.")]
    public void Detect_EnglishSentence_IsEnglish(string text) =>
        _sut.Detect(text).ShouldBe("en");

    [Theory]
    [InlineData("He añadido leche a la lista de la compra.")]
    [InlineData("Mañana hay reunión a las 10 con el equipo de marketing.")]
    [InlineData("El temporizador ha terminado")]
    public void Detect_SpanishSentence_IsSpanish(string text) =>
        _sut.Detect(text).ShouldBe("es");

    // Everything a satellite says goes through the same voice, the approval question and its
    // reasons among them: Spanish around English tool names and titles must never be taken for
    // English and read by the English voice.
    [Theory]
    [InlineData("¿Apruebas git push? Di sí o no.")]
    [InlineData("No entendí. ¿Apruebas shell? Di sí o no.")]
    [InlineData("¿Apruebas run_command y write_file? Di sí o no.")]
    [InlineData("¿Apruebas home_assistant_call_service? Di sí o no.")]
    [InlineData("Esto no parece parte de lo que pediste.")]
    [InlineData("Se ejecuta en tu ordenador y no he podido comprobarlo.")]
    [InlineData("Timer pasta ha terminado")]
    [InlineData("Pongo Stranger Things en Netflix en la tele del salón.")]
    [InlineData("Reproduciendo Shape of You de Ed Sheeran en Spotify.")]
    [InlineData("He enviado el email a John Smith.")]
    public void Detect_SpanishAroundEnglishNames_IsNeverEnglish(string text) =>
        _sut.Detect(text).ShouldNotBe("en");

    // The known price of the shipped bar, pinned so that moving the bar shows what it changes: a
    // Spanish sentence that is mostly an English title is taken for English.
    [Theory]
    [InlineData("Pongo Breaking Bad.")]
    [InlineData("Pongo The Dark Side of the Moon de Pink Floyd.")]
    public void Detect_SpanishThatIsMostlyAnEnglishTitle_IsTakenForEnglish(string text) =>
        _sut.Detect(text).ShouldBe("en");

    // Why the approval question states its language (RequestApprovalTool) and does not leave it to
    // be told: over enough tool names its letters are English.
    [Fact]
    public void Detect_ApprovalQuestionOverManyToolNames_IsTakenForEnglish() =>
        _sut.Detect("¿Apruebas run_command, write_file, download_file, send_email? Di sí o no.").ShouldBe("en");

    // Too little to tell, or nothing a language shows in: the caller keeps the voice it had.
    [Theory]
    [InlineData("")]
    [InlineData("42")]
    [InlineData("No")]
    [InlineData("Done.")]
    public void Detect_TooLittleToTell_IsNoLanguage(string text) =>
        _sut.Detect(text).ShouldBeNull();

    [Fact]
    public void Construct_LanguageItHasNoModelFor_Throws() =>
        Should.Throw<ArgumentException>(() => new LinguaLanguageDetector(["es", "xx"], 0.75));
}