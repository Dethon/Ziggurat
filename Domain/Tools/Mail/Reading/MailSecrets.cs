using System.Text;
using System.Text.RegularExpressions;

namespace Domain.Tools.Mail.Reading;

// What a message sends its reader to let them in somewhere: a code to type, a link that resets a password or signs in. An
// agent with both the mail and a browser could be talked into taking an account with either, so no text of a message leaves
// without passing here, and its subject and preview are written to the index already judged (user's decision, 2026-12-31).
//
// Told by pattern, in Spanish and English: some are missed, and a number that only looks like a code beside words about
// one is lost to the reader, who is told where to see it.
public static partial class MailSecrets
{
    public const string Code = "[code withheld: open it in Outlook]";
    public const string Link = "[link withheld: open it in Outlook]";

    private const int Before = 110;
    private const int After = 60;

    // As much of an address as is judged: longer than any is, and somebody else chose how long this one is.
    private const int MostOfAnAddress = 4096;

    // `about`: what else is known of the message, its subject where this is its text.
    public static string Withhold(string text, string about = "")
    {
        var message = $"{about}\n{text}";
        var isWayIn = (LetsIn().IsMatch(message) || SaysCode(message)) && ForAWhile().IsMatch(message);
        return WithholdCodes(WithholdLinks(text, isWayIn), about, Booking().IsMatch(message));
    }

    private static string WithholdLinks(string text, bool isWayIn) => MailLinks.Replace(text, link =>
    {
        // An address by itself is named by the words that lead to it.
        var before = text[Math.Max(0, link.At - Before)..link.At];
        var called = link.Name.Length > 0 ? link.Name : before[(before.LastIndexOf('\n') + 1)..];
        return !LeadsIn(called, link.Address, isWayIn) ? link.Written
            : link.Name.Length > 0 ? $"{link.Name} {Link}"
            : Link;
    });

    private static bool LeadsIn(string name, string wholeAddress, bool isWayIn) =>
        wholeAddress[..Math.Min(wholeAddress.Length, MostOfAnAddress)] is var address
        && address.StartsWith("http", StringComparison.OrdinalIgnoreCase)
        && (AddressLetsIn().IsMatch(address)
            || HoldsAToken().IsMatch(address)
            && (LetsIn().IsMatch(name) || isWayIn && !Housekeeping().IsMatch(name) && !Housekeeping().IsMatch(address)));

    private static string WithholdCodes(string text, string about, bool isBooking)
    {
        var withheld = new StringBuilder();
        var from = 0;
        var isAboutACode = SaysCode(about, isBooking);
        foreach (Match found in CodeLike().Matches(text))
        {
            if (IsCode(text, found, isAboutACode, isBooking))
            {
                withheld.Append(text, from, found.Index - from).Append(Code);
                from = found.Index + found.Length;
            }
        }

        return withheld.Append(text, from, text.Length - from).ToString();
    }

    private static bool IsCode(string text, Match found, bool isAboutACode, bool isBooking)
    {
        var before = text[Math.Max(0, found.Index - Before)..found.Index];
        var end = found.Index + found.Length;
        var after = text[end..Math.Min(text.Length, end + After)];
        if (Date().IsMatch(found.Value) || NumberOfSomething().IsMatch(before) || DateGoesOn().IsMatch(after))
        {
            return false;
        }

        // Letters alone, and what could be a year, are a code only where one is announced.
        return CodeIsNext().IsMatch(Benign().Replace(before, " "))
               || !found.Groups["letters"].Success && !Year().IsMatch(found.Value)
               && (SaysCode($"{before}…", isBooking) || SaysCode($"…{after}", isBooking)
                                                     || isAboutACode && IsAlone(text, found.Index, end));
    }

    // On a line of its own, but for how it is set.
    private static bool IsAlone(string text, int start, int end)
    {
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var lineEnd = text.IndexOf('\n', end) is var next and >= 0 ? next : text.Length;
        return !(text[lineStart..start] + text[end..lineEnd]).Any(char.IsLetterOrDigit);
    }

    private static bool SaysCode(string words, bool isBooking = false) =>
        CodeWords().IsMatch(Benign().Replace(isBooking ? BookingCode().Replace(words, " ") : words, " "));

    // Four to eight digits, together or a space, a hyphen or a table's edge apart; capitals and digits mixed; or two groups
    // of capitals. Never part of a longer number, an address, a price or a phone's.
    [GeneratedRegex(
        """
        (?<![\p{L}\p{N}.,:/\\€$£\#&=+@_%-])
        (?: (?:\p{Lu}{1,3}-)? \d (?:[\ \u00A0|*·-]{0,5}\d){3,7}
          | (?=[A-Z0-9-]{0,9}\d) (?=[A-Z0-9-]{0,9}[A-Z]) [A-Z0-9]{2,5} -? [A-Z0-9]{3,5}
          | (?<letters>[A-Z]{3,5}-[A-Z]{3,5}) )
        (?! [\p{L}\p{N}@/_] | [.,:/-]\p{N} | [\ \u00A0·-]\p{N} | [\ \u00A0]?(?:€|\$|£|%|EUR\b|USD\b|GBP\b|euros?\b) )
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex CodeLike();

    [GeneratedRegex(@"^(?:\d{1,2}[ -]\d{1,2}[ -](?:\d{2}|\d{4})|\d{4}-\d{2}-\d{2})$")]
    private static partial Regex Date();

    [GeneratedRegex(@"^(?:19|20)\d{2}$")]
    private static partial Regex Year();

    [GeneratedRegex(
        @"^\s*(?:de\s+)?(?:ene|feb|mar|abr|may|jun|jul|ago|sep|oct|nov|dic|jan|apr|aug|dec)\p{L}*\b", RegexOptions.IgnoreCase)]
    private static partial Regex DateGoesOn();

    // What the number is, said just before it.
    [GeneratedRegex(
        """
        \b(?: factura | invoice | recibo | receipt | pedido | order | compra | purchase | contrato | contract | p[óo]liza | policy
            | expediente | case | ticket | incidencia | referencia | reference | ref | seguimiento | tracking | env[íi]o | shipment
            | albar[áa]n | cliente | customer | socio | member | reserva | booking | localizador | reservation | vuelo | flight
            | tel[ée]fono | phone | tel | m[óo]vil | cuenta | account | iban | tarjeta | card | (?:terminada|acabada)\ en | ending\ in
            | cp | c[óo]digo\ postal | postal\ code | zip(?:\ code)? | importe | total | amount )
        \b (?: [\s:.#*|ºª°-] | n[úu]m(?:ero)?\b | number\b | no\b | n\b | id\b | is\b | es\b | de\b | del\b | cliente\b | pedido\b )* $
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NumberOfSomething();

    [GeneratedRegex(
        """
        \b(?: (?:verification|security|access|one[\s-]time|single[\s-]use|log[\s-]?in|sign[\s-]?in|authentication|authori[sz]ation
              |confirmation|activation|temporary|recovery|two[\s-]factor|2fa|sms)\s+(?:code|password|passcode|pin|key)
            | (?:your|this|following|enter|use)\s+(?:[\p{L}\p{N}&.'-]+\s+){0,2}(?:code|passcode|pin)
            | code\s+(?:below|to|for)
            | passcode | otp
            | c[óo]digo\s+(?:[\p{L}\p{N}]+\s+){0,2}(?:verificaci[óo]n|seguridad|acceso|confirmaci[óo]n|autenticaci[óo]n|autorizaci[óo]n
              |activaci[óo]n|validaci[óo]n|recuperaci[óo]n|firma|sesi[óo]n|solo\s+uso|sms)
            | (?:tu|su|este|siguiente|introduce|usa|utiliza)\s+(?:[\p{L}\p{N}]+\s+)?c[óo]digo
            | c[óo]digo\s+para
            | (?:clave|contrase[ñn]a|pin)\s+(?:[\p{L}\p{N}]+\s+){0,2}(?:solo\s+uso|temporal|provisional|acceso|firma|din[áa]mica|seguridad)
            | (?:tu|su)\s+(?:clave|pin|contrase[ñn]a) )\b
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex CodeWords();

    // Close enough to say that what follows is one, whatever it looks like.
    [GeneratedRegex(@"\b(?:code|passcode|c[óo]digo|pin|otp|clave)\b[^\p{L}\p{N}]{0,15}(?:(?:is|es)\b[^\p{L}\p{N}]{0,10})?$", RegexOptions.IgnoreCase)]
    private static partial Regex CodeIsNext();

    // Codes that let nobody in.
    [GeneratedRegex(
        """
        \b(?: (?:promo(?:tion(?:al)?)?|discount|coupon|voucher|gift|postal|zip|post|order|booking|product|item|referral|invit(?:e|ation)
              |country|area|dialling|qr|bar|dress|tax|source|customer|tracking)\s+(?:code|pin)
            | c[óo]digo\s+(?:de\s+|del\s+)?(?:promocional|promoci[óo]n|descuento|cup[óo]n|postal|pedido|reserva|producto|cliente|barras|qr
              |invitaci[óo]n|amigo|art[íi]culo|seguimiento|pa[íi]s|env[íi]o|regalo|civil|penal|fuente) )\b
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Benign();

    // A stay's or a flight's confirmation code is its number, asked for at a desk.
    [GeneratedRegex(@"\b(?:confirmation\s+code|c[óo]digo\s+de\s+confirmaci[óo]n)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BookingCode();

    [GeneratedRegex(
        @"\b(?:your\s+(?:booking|reservation|trip|flight|stay)|tu\s+(?:reserva|vuelo|estancia|viaje)|su\s+(?:reserva|vuelo|estancia|viaje)|check-?in|embarque|boarding)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex Booking();

    [GeneratedRegex(
        """
        \b(?: (?:reset|resets|resetting|change|choose|create|set|recover|forgot|forgotten|restable[cz]\p{L}*|recuper\p{L}*|cambi\p{L}*
              |crea\p{L}*|eleg\p{L}*|elig\p{L}*|olvid\p{L}*)\b[^.\n]{0,30}\b(?:password|passcode|contrase[ñn]a|clave)
            | (?:verify|verif\p{L}*|confirm\p{L}*|validat\p{L}*|valida\p{L}*|activat\p{L}*|activa\p{L}*|unlock|desbloque\p{L}*)
              \b[^.\n]{0,30}\b(?:e-?mail|correo|account|cuenta|identity|identidad|log[\s-]?in|sign[\s-]?in|acceso|inicio\s+de\s+sesi[óo]n)
            | magic\s+link | sign-?in\s+link | log-?in\s+link | enlace\s+(?:m[áa]gico|de\s+(?:acceso|inicio)) )\b
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex LetsIn();

    [GeneratedRegex(
        """
        (?:reset|forgot|recover|restablecer|recuperar|change)[-_/]?(?:your[-_]?)?(?:password|passwd|pwd|contrasena|contrase%C3%B1a|clave|credentials)
        | (?:password|passwd|pwd|contrasena|clave)s?[-_/]?(?:reset|recover|change|restablecer|olvidad)
        | magic[-_]?link | passwordless
        | (?:verify|confirm|activate|validate|verificar|confirmar|activar)[-_/]?(?:your[-_]?)?(?:e?mail|account|user|cuenta|correo|registration|signup)
        | [?&](?:reset|activation|confirmation|verification|login|otp|magic|recovery)[-_]?(?:token|code|key|id)?=
        | [?&](?:code|pin|token)=\d{4,8}(?:&|\#|$)
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex AddressLetsIn();

    // Something nobody chose, which is what makes an address worth keeping to oneself.
    [GeneratedRegex(@"^https?://[^/]+/.*[\w%~.-]{16,}", RegexOptions.IgnoreCase)]
    private static partial Regex HoldsAToken();

    // Said of what lets in for a while, or once, and of what nobody may have asked for.
    [GeneratedRegex(
        """
        \b(?: expires? | expir\p{L}* | caduc\p{L}* | valid\s+(?:for|until) | v[áa]lid[oa]s?\s+(?:durante|hasta|por)
            | (?:only|just)\s+(?:be\s+used\s+)?once | un[ao]?\s+sol[ao]\s+(?:vez|uso)
            | (?:didn['’]?t|did\s+not|haven['’]?t)\s+(?:request|ask|make|try|sign) | wasn['’]?t\s+you
            | no\s+(?:lo\s+)?(?:has|ha|hayas|haya)\s+(?:solicitado|pedido|sido|intentado|realizado)
            | (?:ignore|disregard)\s+this | (?:ignora|ignore)\s+este )\b
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex ForAWhile();

    [GeneratedRegex(
        @"unsubscribe|opt-?out|baja\b|preferenc|privac|policy|pol[íi]tica|terms|t[ée]rminos|condiciones|legal|help|ayuda|support|soporte|contact|facebook|instagram|twitter|linkedin|youtube|play\.google|apps\.apple",
        RegexOptions.IgnoreCase)]
    private static partial Regex Housekeeping();
}