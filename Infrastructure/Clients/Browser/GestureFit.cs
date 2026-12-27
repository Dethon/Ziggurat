using System.Text.Json;
using Domain.Contracts;

namespace Infrastructure.Clients.Browser;

// Why a gesture is one its control does not take, asked of the page rather than read out of Playwright's words for it:
// a select on a link, words in a number field, an option that is not there. Tried again it fails the same, so what is
// said is what to do instead.
internal static class GestureFit
{
    private const int MaxOptionsTold = 40;

    // As Playwright aims: a label stands for its control, and an option is named by its value or its label.
    private const string ControlScript = $$"""
        ({ selector, value }) => {
            {{RefScripts.Deep}}
            let el = findDeep(selector);
            if (!el) return null;
            const fields = 'input, textarea, select, button, a, [role=button], [role=link], [role=checkbox], [role=radio]';
            if (!el.matches(fields) && !el.isContentEditable) el = el.closest('label')?.control ?? el;
            // Its role says what it is to who uses it, and is asked only of an element that is no control by itself: a
            // field that opens a calendar calls itself a button, and takes text.
            const inputs = new Map([['checkbox', 'checkbox'], ['radio', 'radio'], ['file', 'file'],
                ['button', 'button'], ['submit', 'button'], ['reset', 'button'], ['image', 'button']]);
            const roles = new Map([['checkbox', 'checkbox'], ['switch', 'checkbox'], ['radio', 'radio'],
                ['button', 'button'], ['link', 'link']]);
            const kind = el.localName === 'input' ? inputs.get(el.type) ?? 'field'
                : el.localName === 'select' ? 'select'
                : el.localName === 'textarea' || el.isContentEditable ? 'field'
                : el.localName === 'button' ? 'button'
                : el.localName === 'a' ? 'link'
                : roles.get(el.getAttribute('role')) ?? 'other';
            const oneLine = text => text.trim().replace(/\s+/g, ' ');
            const isNamed = option => option.value === value || oneLine(option.label) === oneLine(value);
            // One of these takes a value it cannot read as none, and says nothing.
            const takes = () => {
                if (el.localName !== 'input') return true;
                if (el.type === 'number') return !isNaN(Number(value));
                if (!['date', 'time', 'datetime-local', 'month', 'week', 'color', 'range'].includes(el.type)) return true;
                const tried = el.cloneNode();
                tried.value = value.trim();
                return el.type === 'range' ? Number(tried.value) === Number(value)
                    : el.type === 'color' ? tried.value === value.trim().toLowerCase()
                    : tried.value !== '' || !value.trim();
            };
            return {
                kind,
                type: kind === 'field' ? el.type ?? '' : '',
                takesValue: kind === 'field' && takes(),
                held: kind === 'field' ? String(el.value ?? '') : '',
                readOnly: el.readOnly === true || el.getAttribute('aria-readonly') === 'true',
                min: el.min ?? '',
                max: el.max ?? '',
                options: kind === 'select' ? [...el.options].map(option => (
                    { label: oneLine(option.label).substring(0, 80), named: isNamed(option), disabled: option.matches(':disabled') })) : []
            };
        }
        """;

    internal sealed record Option(string Label, bool Named, bool Disabled);

    // The value is the gesture's: takesValue, whether the control reads it as it is written.
    internal sealed record Control(
        string Kind, string Type, bool TakesValue, string Held, bool ReadOnly, string Min, string Max, IReadOnlyList<Option> Options)
    {
        // Typed part by part, in the order the page shows them.
        public bool IsInParts => Type is "date" or "time" or "datetime-local" or "month" or "week";

        // What it makes of the keys typed in it is only known from what it holds after them.
        public bool ReadsKeys => IsInParts || Type is "number";

        // Keys do nothing to it, or something else.
        public bool IsSetWhole => Type is "color" or "range" || (IsInParts && TakesValue);
    }

    // Null where there is none to ask.
    public static async Task<Control?> ControlAsync(AccessibilitySnapshotService.RefTarget target, WebActionRequest request)
    {
        var asked = new { selector = target.Selector, value = request.Value ?? "" };
        var told = await target.Frame.EvaluateAsync<JsonElement?>(ControlScript, asked).IfBetweenDocumentsAsync(null);
        return told?.Deserialize<Control>(JsonSerializerOptions.Web);
    }

    // Null where the control takes the gesture, whatever else stopped it.
    public static async Task<GestureBlock?> MisfitAsync(
        AccessibilitySnapshotService.RefTarget target, WebActionRequest request) =>
        TakesText(request) || request.Action is WebActionType.Select
            ? Misfit(await ControlAsync(target, request), request)
            : null;

    public static GestureBlock? Misfit(Control? control, WebActionRequest request) => control switch
    {
        null => null,
        _ when !TakesText(request) => OfSelect(request.Ref!, control),
        // Typed as the page shows it, and not as the field takes it whole: whether it reads that is seen after.
        { ReadsKeys: true } when request.Action is WebActionType.Type => OfText(request.Ref!, control with { TakesValue = true }),
        _ => OfText(request.Ref!, control)
    };

    // Null where the control, asked once the value was typed in it, holds that.
    public static GestureBlock? Misread(Control control, WebActionRequest request) =>
        !control.ReadsKeys || TypedValue.IsHeld(request.Value ?? "", control.Held, control.Type == "number") ? null
        : control.Held == "" ? OfText(request.Ref!, control with { TakesValue = false })
        : Unfit($"{request.Ref} holds {control.Held} now, and not what was typed.", Written(control));

    private static bool TakesText(WebActionRequest request) =>
        request.Action is WebActionType.Fill or WebActionType.Type or WebActionType.Clear;

    private static GestureBlock? OfText(string @ref, Control control) => control switch
    {
        { Kind: "button" or "link" } => Unfit(
            $"{@ref} is a {control.Kind}, and takes no text.",
            "Click it. If the text belongs in a field, act on that by its own ref."),
        { Kind: "checkbox" or "radio" } => Unfit(
            $"{@ref} is {Ticked(control)}, and takes no text.", "Click it to tick it, or a ticked checkbox to untick it."),
        { Kind: "file" } => Unfit(
            $"{@ref} takes a file, and no text.", "Give it the file with action upload, its path as the value."),
        { Kind: "select" } => Unfit(
            $"{@ref} is a <select>, and takes no text.", $"Pick from it with action select. {Offered(control)}"),
        { Kind: "other" } => Unfit(
            $"{@ref} is no field, and takes no text.",
            "Click it, and type in the field that opens; or call web_snapshot to find the field beside it."),
        { ReadOnly: true } => new GestureBlock(
            $"{@ref} is read-only: the page fills it in, and takes no text for it.",
            "Click it and pick from what opens (a calendar, a list), or use the control beside it.",
            WebActionStatus.NotActionable),
        { TakesValue: false } => Unfit($"{@ref} takes {Wanted(control.Type)}, and the value is none.", Written(control)),
        _ => null
    };

    private static GestureBlock? OfSelect(string @ref, Control control) => control switch
    {
        { Kind: "link" or "button" or "other" } => Unfit(
            $"{@ref} {(control.Kind == "other" ? "is no <select>" : $"is a {control.Kind}")}: select picks from a <select> alone.",
            "Click it, then click the option it opens: the diff lists those with their refs."),
        { Kind: "field" } => Unfit(
            $"{@ref} is no <select>: select picks from one alone.",
            "Type into it and click the option it then lists, or fill it where it takes any text."),
        { Kind: "file" } => Unfit(
            $"{@ref} takes a file: select picks from a <select> alone.",
            "Give it the file with action upload, its path as the value."),
        { Kind: not "select" } => Unfit(
            $"{@ref} is {Ticked(control)}: select picks from a <select> alone.", "Click it to pick it."),
        _ when !control.Options.Any(option => option.Named) => Unfit(
            $"{@ref} has no such option.", $"{Offered(control)} If yours depends on another field, set that first."),
        _ when control.Options.Where(option => option.Named).All(option => option.Disabled) => new GestureBlock(
            $"That option of {@ref} is disabled: the page does not offer it now.",
            $"{Offered(control)} If only the disabled one will do, look at what the page wants first.",
            WebActionStatus.NotActionable),
        _ => null
    };

    private static GestureBlock Unfit(string message, string hint) => new(message, hint, WebActionStatus.InvalidRequest);

    private static string Ticked(Control control) => control.Kind == "radio" ? "a radio button" : "a checkbox";

    // Those that can be picked. The page's own words, so told in the hint and in quotes.
    private static string Offered(Control control)
    {
        var offered = control.Options.Where(option => option is { Disabled: false, Label.Length: > 0 })
            .Select(option => $"\"{option.Label}\"").ToList();
        return offered.Count == 0
            ? "It offers none now."
            : $"It offers {string.Join(", ", offered.Take(MaxOptionsTold))}"
              + (offered.Count > MaxOptionsTold ? $" and {offered.Count - MaxOptionsTold} more." : ".");
    }

    private static string Wanted(string type) => type switch
    {
        "number" or "range" => "a number",
        "color" => "a colour",
        "time" => "a time",
        _ => "a date"
    };

    private static string Written(Control control) => control.Type switch
    {
        "number" => "Digits alone, with a point for the decimals and no unit: 1234.5.",
        "range" => $"Digits alone, from {(control.Min == "" ? "0" : control.Min)} to {(control.Max == "" ? "100" : control.Max)}, "
                   + "in the steps the page allows.",
        "time" => "Write it as 14:30.",
        "datetime-local" => "Write it as 2026-01-31T14:30.",
        "month" => "Write it as 2026-01.",
        "week" => "Write it as 2026-W05.",
        "color" => "Write it as #ff8800.",
        _ => "Write it as 2026-01-31, whatever order the page shows it in."
    };
}