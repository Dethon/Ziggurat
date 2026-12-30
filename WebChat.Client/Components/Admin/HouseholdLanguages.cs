namespace WebChat.Client.Components.Admin;

// The languages the settings page offers the household's agents to answer in, each in its own name and by the tag
// that is saved. The browser's runtime carries no names for most of them, so they are written here.
public static class HouseholdLanguages
{
    public static readonly IReadOnlyList<(string Tag, string Name)> All =
    [
        ("en", "English"), ("en-GB", "English (United Kingdom)"), ("en-US", "English (United States)"),
        ("es", "Español"), ("es-AR", "Español (Argentina)"), ("es-MX", "Español (México)"),
        ("ca", "Català"), ("eu", "Euskara"), ("gl", "Galego"),
        ("cs", "Čeština"), ("cy", "Cymraeg"), ("da", "Dansk"), ("de", "Deutsch"), ("et", "Eesti"),
        ("fr", "Français"), ("fr-CA", "Français (Canada)"), ("ga", "Gaeilge"), ("hr", "Hrvatski"),
        ("id", "Bahasa Indonesia"), ("is", "Íslenska"), ("it", "Italiano"), ("lv", "Latviešu"), ("lt", "Lietuvių"),
        ("hu", "Magyar"), ("nl", "Nederlands"), ("nb", "Norsk bokmål"), ("pl", "Polski"),
        ("pt", "Português"), ("pt-BR", "Português (Brasil)"), ("ro", "Română"), ("sk", "Slovenčina"),
        ("sl", "Slovenščina"), ("fi", "Suomi"), ("sv", "Svenska"), ("vi", "Tiếng Việt"), ("tr", "Türkçe"),
        ("el", "Ελληνικά"), ("bg", "Български"), ("ru", "Русский"), ("sr", "Српски"), ("uk", "Українська"),
        ("he", "עברית"), ("ar", "العربية"), ("fa", "فارسی"), ("hi", "हिन्दी"), ("th", "ไทย"),
        ("ko", "한국어"), ("ja", "日本語"), ("zh-Hans", "简体中文"), ("zh-Hant", "繁體中文")
    ];

    // With the one saved, where the page does not name it: a picker that left it out would show, and save, another.
    public static IReadOnlyList<(string Tag, string Name)> With(string? saved) =>
        string.IsNullOrEmpty(saved) || All.Any(language => language.Tag == saved) ? All : [(saved, saved), .. All];
}