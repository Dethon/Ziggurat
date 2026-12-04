using System.Text.RegularExpressions;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The default patterns, and the regex each one's words become.
public partial class ModalDismisser
{
    // _textPatternRegexes is built from _defaultPatterns: both stay in this file, in this order, since
    // static initializers across partial files run in no defined order.
    private static readonly IReadOnlyList<ModalPattern> _defaultPatterns =
    [
        new(
            Type: ModalType.CookieConsent,
            ContainerSelector:
            "[class*='cookie'], [id*='cookie'], [class*='consent'], [id*='consent'], [class*='gdpr'], [id*='gdpr'], [class*='onetrust'], [id*='onetrust']",
            ButtonSelectors:
            [
                "button[class*='accept'], button[id*='accept']",
                "button[class*='agree'], button[id*='agree']",
                "button[class*='allow'], button[id*='allow']",
                "a[class*='accept'], a[id*='accept']",
                "#onetrust-accept-btn-handler",
                ".onetrust-close-btn-handler",
                "#CybotCookiebotDialogBodyLevelButtonLevelOptinAllowAll",
                "[data-testid*='accept']",
                "[data-action*='accept']"
            ],
            ButtonTextPatterns:
            ["accept", "agree", "allow", "ok", "got it", "aceptar", "acepto", "entendido", "permitir"]
        ),

        new(
            Type: ModalType.AgeGate,
            ContainerSelector:
            "[class*='age'], [id*='age'], [class*='verify'], [id*='verify'], [class*='adult'], [id*='adult'], [class*='18'], [id*='18'], [class*='ageDisclaimer'], [class*='age-disclaimer']",
            ButtonSelectors:
            [
                "button[class*='enter'], button[id*='enter']",
                "button[class*='confirm'], button[id*='confirm']",
                "button[class*='yes'], button[id*='yes']",
                "button[class*='over18'], button[class*='Over18']",
                "a[class*='enter'], a[id*='enter']",
                "a[class*='yes'], a[id*='yes']",
                "[data-action*='enter']",
                "[data-action*='confirm']",
                "[data-label*='over18']"
            ],
            ButtonTextPatterns:
            ["yes", "enter", "confirm", "i am", "soy mayor", "si", "entrar", "over 18", "over 21", "i'm over"]
        ),

        new(
            Type: ModalType.Newsletter,
            ContainerSelector:
            "[class*='newsletter'], [id*='newsletter'], [class*='subscribe'], [id*='subscribe'], [class*='popup'], [class*='modal'], [class*='overlay']",
            ButtonSelectors:
            [
                "[class*='close'], [id*='close']",
                "[aria-label*='close'], [aria-label*='dismiss'], [aria-label*='cerrar']",
                "button[class*='dismiss']",
                ".modal-close, .popup-close, .close-button",
                "[data-dismiss='modal']",
                "button.close",
                "button:has(svg[class*='close'])",
                "[class*='icon-close']"
            ],
            ButtonTextPatterns: ["close", "no thanks", "dismiss", "not now", "maybe later", "cerrar", "no gracias"]
        ),

        new(
            Type: ModalType.Notification,
            ContainerSelector:
            "[class*='notification'], [id*='notification'], [class*='push'], [id*='push'], [class*='alert']",
            ButtonSelectors:
            [
                "button[class*='decline']",
                "button[class*='deny']",
                "button[class*='later']",
                "button[class*='no']",
                "[data-action*='decline']"
            ],
            ButtonTextPatterns: ["no", "later", "dismiss", "not now", "deny", "block", "no gracias", "ahora no"]
        )
    ];

    private static ModalPattern PatternFor(ModalType kind) => _defaultPatterns.First(p => p.Type == kind);

    private static readonly AriaRole[] _textPatternRoles = [AriaRole.Button, AriaRole.Link];

    // Playwright matches a role locator's Name case-insensitively as a substring, so the alternation of the
    // escaped words selects exactly their union. Keyed by pattern instance, not ModalType: a pattern built
    // elsewhere that reuses a default Type gets a regex from its own words, not the default's.
    private static readonly Dictionary<ModalPattern, Regex> _textPatternRegexes =
        new(
            _defaultPatterns
                .Where(p => p.ButtonTextPatterns is { Count: > 0 })
                .Select(p => new KeyValuePair<ModalPattern, Regex>(p, new Regex(
                    string.Join("|", p.ButtonTextPatterns!.Select(Regex.Escape)),
                    RegexOptions.IgnoreCase | RegexOptions.Compiled))),
            ReferenceEqualityComparer.Instance);

    internal static Regex TextPatternRegexFor(ModalPattern pattern) =>
        _textPatternRegexes.TryGetValue(pattern, out var cached)
            ? cached
            : new Regex(
                string.Join("|", pattern.ButtonTextPatterns!.Select(Regex.Escape)),
                RegexOptions.IgnoreCase);

    private static int IndexOfTextMatch(IReadOnlyList<string> texts, string textPattern)
    {
        for (var i = 0; i < texts.Count; i++)
        {
            if (texts[i].Contains(textPattern, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}