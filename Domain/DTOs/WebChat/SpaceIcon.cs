namespace Domain.DTOs.WebChat;

// What a space's icon draws. The orbit is everyone's; the cat is the one a person picks for their own
// device (Herfluffness, the white cat the deployment is named for).
public enum SpaceMark
{
    Orbit,
    Cat
}

// The home screen icon of a space, and of a built app, drawn in its accent colour (or a built app's
// own drawing, Badged): one frame, served by the chat client's host and the apps server, so the two
// never drift. Anything but a hex colour draws the default accent and anything but a mark's exact name
// the orbit, so nothing in a query string can ever become markup.
public static class SpaceIcon
{
    public const string Path = "/icon.svg";
    public const string TabPath = "/tab-icon.svg";

    private const string CatName = "cat";
    private const string BadgeDisc = "#16192a";
    private const string BadgeSteps = "#fbbf24";

    public static SpaceMark MarkOf(string? name) => name == CatName ? SpaceMark.Cat : SpaceMark.Orbit;

    public static string Url(string color, SpaceMark mark = SpaceMark.Orbit) => Path + Query(color, mark);

    public static string TabUrl(string color, SpaceMark mark = SpaceMark.Orbit) => TabPath + Query(color, mark);

    public static string Svg(string? color, SpaceMark mark = SpaceMark.Orbit) => mark switch
    {
        // The cat is her own colours whatever the space, so the badge's disc says which space this is.
        SpaceMark.Cat => Framed(CatDrawing, disc: Accent(color), steps: BadgeDisc),
        _ => Framed(Orbit(Accent(color)), BadgeDisc, BadgeSteps)
    };

    // A browser tab's: the orbit alone, since at sixteen pixels the badge is a smudge on it. The cat
    // keeps her badge, the only place she carries the space's colour.
    public static string Tab(string? color, SpaceMark mark = SpaceMark.Orbit) => mark switch
    {
        SpaceMark.Cat => Svg(color, mark),
        _ => $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="38 55 396 396">{Orbit(Accent(color))}</svg>"""
    };

    // An app's own drawing (AppIcon), framed as every app's icon is: put in as a picture, never as markup,
    // so nothing of it runs or loads and none of its ids meets the frame's.
    public static string Badged(byte[] drawing) =>
        Framed(
            $"""<image href="data:image/svg+xml;base64,{Convert.ToBase64String(drawing)}" x="0" y="0" width="512" height="512"/>""",
            BadgeDisc,
            BadgeSteps);

    // The colour of the bar an installed app's icon sits on (the manifest's theme colour, a desktop
    // window's title bar): the space's own would hide a mark drawn in it. So it is the nearest shade of
    // it the mark stands out from, darker where that can be reached and lighter where the colour is
    // already too dark.
    public static string BarColor(string? color)
    {
        var accent = Channels(Accent(color));
        var towards = Contrast(Luminance(accent), 0) >= BarContrast ? 0 : 255;
        var shade = Enumerable.Range(1, BarSteps)
            .Select(step => accent.Select(c => (int)Math.Round(c + (towards - c) * step / (double)BarSteps)).ToArray())
            .First(mixed => mixed.All(c => c == towards)
                || Contrast(Luminance(accent), Luminance(mixed)) >= BarContrast);
        return $"#{shade[0]:x2}{shade[1]:x2}{shade[2]:x2}";
    }

    // What a sixteen-pixel mark needs to be seen (WCAG's figure for graphics).
    private const double BarContrast = 3;
    private const int BarSteps = 20;

    private static int[] Channels(string hex)
    {
        var digits = hex.Length == 4 ? string.Concat(hex[1..].Select(c => $"{c}{c}")) : hex[1..7];
        return [.. Enumerable.Range(0, 3).Select(i => Convert.ToInt32(digits.Substring(i * 2, 2), 16))];
    }

    private static double Luminance(int[] channels)
    {
        var linear = channels
            .Select(c => c / 255.0)
            .Select(v => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4))
            .ToArray();
        return 0.2126 * linear[0] + 0.7152 * linear[1] + 0.0722 * linear[2];
    }

    private static double Contrast(double one, double other) =>
        (Math.Max(one, other) + 0.05) / (Math.Min(one, other) + 0.05);

    private static string Accent(string? color) =>
        SpaceConfig.IsValidHexColor(color) ? color! : SpaceConfig.DefaultAccentColor;

    // The orbit's address names no mark: it is the address every installed app's manifest already links.
    private static string Query(string color, SpaceMark mark) =>
        $"?color={Uri.EscapeDataString(color)}" + (mark == SpaceMark.Cat ? $"&mark={CatName}" : "");

    // A centre and three satellites on a ring, large enough that the badge's cut breaks the ring.
    private static string Orbit(string fill) =>
        $"""<circle cx="236" cy="236" r="170" fill="none" stroke="{fill}" stroke-width="22"/><circle cx="236" cy="236" r="72" fill="{fill}"/><circle cx="89" cy="151" r="44" fill="{fill}"/><circle cx="383" cy="151" r="44" fill="{fill}"/><circle cx="236" cy="406" r="44" fill="{fill}"/>""";

    // A white cat with a light pink nose and a yellow crown, on a navy tile.
    private const string CatDrawing =
        """<rect width="512" height="512" rx="116" fill="#1a1a2e"/><g transform="translate(236 244) scale(0.84) translate(-236 -226)"><path d="M96 150L176 196Q236 176 296 196L376 150L392 280Q392 400 236 400Q80 400 80 280Z" fill="#ffffff" stroke="#ffffff" stroke-width="30" stroke-linejoin="round"/><polygon points="176,144 172,64 208,102 236,50 264,102 300,64 296,144" fill="#fbbf24" stroke="#fbbf24" stroke-width="14" stroke-linejoin="round"/><ellipse cx="180" cy="286" rx="20" ry="27" fill="#1a1a2e"/><ellipse cx="292" cy="286" rx="20" ry="27" fill="#1a1a2e"/><polygon points="220,328 252,328 236,346" fill="#f9a8c4" stroke="#f9a8c4" stroke-width="10" stroke-linejoin="round"/></g>""";

    // The square, the cut the corner badge sits in, and the badge: the Ziggurat mark every app's icon carries.
    private static string Framed(string drawing, string disc, string steps) =>
        $$"""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512" width="512" height="512">
              <defs>
                <clipPath id="cut"><path clip-rule="evenodd" d="M0 0H512V512H0Z M318 418a100 100 0 1 0 200 0a100 100 0 1 0 -200 0Z"/></clipPath>
              </defs>
              <g clip-path="url(#cut)">
                {{drawing}}
              </g>
              <g>
                <circle cx="418" cy="418" r="82" fill="{{disc}}"/>
                <g fill="{{steps}}" transform="translate(350.8 353.6) scale(5.6)"><path d="M9 3h6v4H9z"/><path d="M6 9h12v4H6z"/><path d="M3 15h18v5H3z"/></g>
              </g>
            </svg>
            """;
}