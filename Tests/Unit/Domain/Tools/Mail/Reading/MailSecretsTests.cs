using Domain.Tools.Mail.Reading;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail.Reading;

public class MailSecretsTests
{
    [Theory]
    [InlineData("Your verification code is 481516.", "481516")]
    [InlineData("481516 is your Contoso verification code", "481516")]
    [InlineData("Use this code to sign in:\n\n**481 516**\n\nIt expires in 10 minutes.", "481 516")]
    [InlineData("Enter the code\n\n| 4 | 8 | 1 | 5 | 1 | 6 |\n| --- | --- | --- | --- | --- | --- |", "4 | 8 | 1 | 5 | 1 | 6")]
    [InlineData("G-481516 is your Google verification code.", "G-481516")]
    [InlineData("Your one-time password: X7K9QP", "X7K9QP")]
    [InlineData("Your sign-in code: XKC-DFG", "XKC-DFG")]
    [InlineData("OTP 4815 for your purchase of 12.50 EUR", "4815")]
    [InlineData("Tu código de verificación es 481516", "481516")]
    [InlineData("Introduce el siguiente código para continuar: 4815", "4815")]
    [InlineData("Su clave de un solo uso para firmar la operación es: 48151623", "48151623")]
    [InlineData("Código de seguridad\n\n# 481516\n\nNo lo compartas con nadie.", "481516")]
    [InlineData("Tu contraseña temporal es AB12CD34", "AB12CD34")]
    [InlineData("[hidden: Tu código es 481-516] Hola", "481-516")]
    [InlineData("Your PIN is 2026", "2026")]
    public void ACode_IsWithheld(string text, string code)
    {
        var said = MailSecrets.Withhold(text);

        said.ShouldNotContain(code);
        said.ShouldBe(text.Replace(code, MailSecrets.Code));
    }

    [Theory]
    [InlineData("Tu factura nº 48151623 de diciembre ya está disponible. Importe: 1234,56 €")]
    [InlineData("Invoice number 481516, dated 31-12-2026, for $4815")]
    [InlineData("Hemos recibido tu pedido 403-1234567-1234567 y llegará el 31 de diciembre")]
    [InlineData("Order #481516 has shipped. Tracking number: ZX48151623")]
    [InlineData("Llámanos al 600 123 456 o al +34 910 48 15 16")]
    [InlineData("Usa el código promocional VERANO25 antes del 15 de enero de 2027")]
    [InlineData("Use promo code WINTER2026 and save 4815 points")]
    [InlineData("Nuestra dirección: Calle Mayor 5, código postal 28013, Madrid")]
    [InlineData("Tu reserva está confirmada. Código de confirmación: HM4815AB. Entrada: 2026-12-31")]
    [InlineData("Meeting on 2026-12-31 at 10:30, room 4815")]
    [InlineData("Your statement for the card ending in 4815 is ready")]
    [InlineData("El código es sencillo de leer y tiene 1500 líneas, pedido 481516")]
    public void ANumberThatLetsNobodyIn_IsNot(string text) => MailSecrets.Withhold(text).ShouldBe(text);

    // The words that say what a number is may be the subject's alone.
    [Fact]
    public void ANumberByItself_IsACode_WhereTheSubjectSaysSo()
    {
        const string text = "Hola Ana:\n\n**481516**\n\nEl equipo de Contoso, calle Mayor 4815";

        MailSecrets.Withhold(text, about: "Tu código de acceso")
            .ShouldBe($"Hola Ana:\n\n**{MailSecrets.Code}**\n\nEl equipo de Contoso, calle Mayor 4815");
        MailSecrets.Withhold(text, about: "Resumen de actividad").ShouldBe(text);
    }

    [Theory]
    [InlineData("[Reset your password](https://contoso.example/r/9f8e7d6c5b4a39281706)", "Reset your password")]
    [InlineData("[Restablecer contraseña](https://contoso.example/r/9f8e7d6c5b4a39281706)", "Restablecer contraseña")]
    [InlineData("[Click here](https://contoso.example/account/password-reset?t=9f8e)", "Click here")]
    [InlineData("[Confirma tu correo](https://click.contoso.example/ls/click?upn=u001.9f8e7d6c5b4a39281706)", "Confirma tu correo")]
    [InlineData("[Activa tu cuenta](https://contoso.example/a/9f8e7d6c5b4a39281706)", "Activa tu cuenta")]
    [InlineData("[Entrar](https://contoso.example/login?otp=481516)", "Entrar")]
    public void ALinkThatLetsItsReaderIn_IsWithheld(string text, string name) =>
        MailSecrets.Withhold($"Hola. {text} Adiós.").ShouldBe($"Hola. {name} {MailSecrets.Link} Adiós.");

    [Fact]
    public void AnAddressByItself_IsNamedByWhatLeadsToIt()
    {
        MailSecrets.Withhold("To reset your password, go to https://contoso.example/r/9f8e7d6c5b4a39281706\nBye")
            .ShouldBe($"To reset your password, go to {MailSecrets.Link}\nBye");
        // An address for a name says as much as the address.
        MailSecrets.Withhold("[https://contoso.example/reset-password/9f8e](https://contoso.example/reset-password/9f8e)")
            .ShouldBe(MailSecrets.Link);
    }

    // A message that signs its reader in names its link anything at all; its housekeeping is still told.
    [Fact]
    public void InAMessageThatLetsIn_AnyLinkWithATokenIsWithheld_ButItsHousekeeping()
    {
        const string text =
            """
            Here is your magic link. It expires in 15 minutes.

            [Continue](https://contoso.example/s/9f8e7d6c5b4a39281706)

            [Privacy](https://contoso.example/privacy/9f8e7d6c5b4a39281706) [Contoso](https://contoso.example/)
            """;

        MailSecrets.Withhold(text).ShouldBe(text.Replace(
            "[Continue](https://contoso.example/s/9f8e7d6c5b4a39281706)", $"Continue {MailSecrets.Link}"));
    }

    [Theory]
    [InlineData("[Ver tu factura](https://click.iberdrola.example/ls/click?upn=u001.9f8e7d6c5b4a39281706)")]
    [InlineData("[Track your parcel](https://contoso.example/t/9f8e7d6c5b4a39281706) before the offer expires")]
    [InlineData("[Iniciar sesión](https://contoso.example/login)")]
    [InlineData("[Escríbenos](mailto:ayuda@contoso.example?subject=Restablecer%20contraseña)")]
    public void AnotherLink_IsNot(string text) => MailSecrets.Withhold(text).ShouldBe(text);

    // Whoever writes the text chooses it, so no pattern may take long over any.
    [Theory]
    [InlineData("code 1 ")]
    [InlineData("[[[[")]
    [InlineData("reset your ")]
    [InlineData("factura n n n ")]
    [InlineData("https://a.example/a")]
    [InlineData("A1-")]
    public void AnyText_IsJudgedInLittleTime(string repeated)
    {
        var text = string.Concat(Enumerable.Repeat(repeated, 200_000 / repeated.Length));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        MailSecrets.Withhold(text, about: "Your code");

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }
}