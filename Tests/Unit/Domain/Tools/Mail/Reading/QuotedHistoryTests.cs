using Domain.Tools.Mail.Reading;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail.Reading;

public class QuotedHistoryTests
{
    private const string Where = "thread.md holds them";

    private const string First =
        """
        Hola Bruno:

        ¿Quedamos el jueves a las diez en la oficina? Llevo yo los planos y las muestras de la madera.

        ¿Vienes con Marta?

        Un saludo,
        Ana
        """;

    // As Outlook, Gmail and a plain-text program quote it, the last with its lines broken anew.
    [Theory]
    [InlineData(
        """
        ---

        **From:** Ana <ana@outlook.example>
        **Sent:** Wednesday, 30 December 2026 10:00
        **To:** Bruno <bruno@example.org>
        **Subject:** Los planos

        Hola Bruno:

        ¿Quedamos el jueves a las diez en la oficina? Llevo yo los planos y las muestras de la madera.

        ¿Vienes con Marta?

        Un saludo,
        Ana
        """, 5)]
    [InlineData(
        """
        El mié, 30 dic 2026 a las 10:00, Ana (<[ana@outlook.example](mailto:ana@outlook.example)>) escribió:

        > Hola Bruno:
        >
        > ¿Quedamos el jueves a las diez en la oficina? Llevo yo los planos y las muestras de la madera.
        >
        > ¿Vienes con Marta?
        >
        > Un saludo,
        > Ana
        """, 5)]
    [InlineData(
        """
        On Wed, Dec 30, 2026 at 10:00 AM Ana
        <ana@outlook.example> wrote:
        > Hola Bruno:
        >
        > ¿Quedamos el jueves a las diez en la
        > oficina? Llevo yo los planos y las
        > muestras de la madera.
        >
        > ¿Vienes con Marta?
        >
        > Un saludo,
        > Ana
        """, 7)]
    public void WhatAnEarlierMessageSays_IsLeftOut(string quoted, int lines)
    {
        var folded = QuotedHistory.Fold($"Perfecto, allí estaré.\n\nBruno\n\n{quoted}", [First], Where);

        folded.ShouldStartWith("Perfecto, allí estaré.\n\nBruno\n");
        folded.ShouldNotContain("planos y las");
        folded.ShouldNotContain("escribió");
        folded.ShouldContain($"lines quoted from earlier messages left out: {Where}]");
        folded.ShouldContain($"[{lines + HeaderLines(quoted)} lines");
    }

    private static int HeaderLines(string quoted) => quoted.StartsWith("---", StringComparison.Ordinal) ? 4 : quoted.StartsWith("On", StringComparison.Ordinal) ? 2 : 1;

    // The words nobody would find again, were they left out with what is around them.
    [Fact]
    public void AnAnswerBetweenTheLines_Stays_WithTheLineItAnswers()
    {
        const string reply =
            """
            Te contesto abajo.

            On Wed, Dec 30, 2026 at 10:00 AM Ana <ana@outlook.example> wrote:
            > Hola Bruno:
            >
            > ¿Quedamos el jueves a las diez en la oficina? Llevo yo los planos y las muestras de la madera.

            Sí.

            > ¿Vienes con Marta?

            No, está de viaje.

            > Un saludo,
            > Ana
            """;

        var folded = QuotedHistory.Fold(reply, [First], Where);

        folded.ShouldContain("las muestras de la madera.\n\nSí.");
        folded.ShouldContain("> ¿Vienes con Marta?");
        folded.ShouldContain("No, está de viaje.");
        folded.ShouldNotContain("Hola Bruno");
        folded.ShouldNotContain("Un saludo");
    }

    // Somebody written to halfway has the beginning nowhere else.
    [Fact]
    public void WhatNoEarlierMessageHereSays_Stays()
    {
        const string reply =
            """
            Me parece bien.

            ---

            **From:** Carla <carla@example.org>
            **Sent:** Wednesday, 30 December 2026 11:00
            **Subject:** Los planos

            El presupuesto final son 1.200 euros, con el transporte incluido.
            """;

        QuotedHistory.Fold(reply, [First], Where).ShouldContain("El presupuesto final son 1.200 euros, con el transporte incluido.");
        QuotedHistory.Fold(reply, [], Where).ShouldBe(reply);
    }

    // Its own signature, and its own list, are its own however often they were sent before.
    [Fact]
    public void WordsOfItsOwn_AreNeverLeftOut()
    {
        const string message = "Llevo yo los planos y las muestras de la madera.\n\nFrom: here on, by train\n\nUn saludo,\nAna";

        QuotedHistory.Fold(message, [First], Where).ShouldBe(message);
    }

    // As a message that could not be delivered shows those of the one that was not.
    [Fact]
    public void HeadersOfNothingSaidBefore_Stay()
    {
        const string bounce = "No se pudo entregar.\n\nReceived: by example\nFrom: Ana <ana@outlook.example>\nDate: Thu, 31 Dec 2026\nSubject: Los planos\nMIME-Version: 1.0";

        QuotedHistory.Fold(bounce, [First], Where).ShouldBe(bounce);
    }

    [Fact]
    public void WordsAfterTheQuote_Stay()
    {
        var folded = QuotedHistory.Fold(
            "On Wed, 30 Dec 2026, Ana wrote:\n> Hola Bruno:\n>\n> ¿Vienes con Marta?\n\nIré yo solo, que ella no puede.", ["Hola Bruno:\n\n¿Vienes con Marta?"], Where);

        folded.ShouldContain("Iré yo solo, que ella no puede.");
        folded.ShouldNotContain("Hola Bruno");
    }

    [Theory]
    [InlineData("> a b c\n")]
    [InlineData("On a b c d e f\n")]
    [InlineData("From: a\nSent: b\n")]
    [InlineData("On On On On ")]
    public void AnyText_IsFoldedInLittleTime(string repeated)
    {
        var text = string.Concat(Enumerable.Repeat(repeated, 200_000 / repeated.Length));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        QuotedHistory.Fold(text, [text, text], Where);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }
}