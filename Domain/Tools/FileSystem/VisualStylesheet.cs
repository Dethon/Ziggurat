namespace Domain.Tools.FileSystem;

// What every visual starts from, kept inside the page so that it looks the same in the chat, downloaded and
// sent. The names are what a page's author is told of (VfsFileShowTool) and are never renamed: kept pages
// use them. A chat that draws one sets `data-theme` on the root, and the device's own setting decides where
// nobody does. The eight series are told apart in their order by a colour-blind reader too, and each reads
// against its surface, so a new value is checked for both.
public static class VisualStylesheet
{
    public const string Css = """

        :root {
            color-scheme: light;
            --text: #2a2118; --text-soft: #7a6a52; --surface: #fffaf1; --line: #e6dbc6; --accent: #e9601f;
            --good: #5aa06e; --warn: #d9a441; --bad: #c0492f;
            --series-1: #2370cd; --series-2: #d4561b; --series-3: #0a8f72; --series-4: #a87400;
            --series-5: #d0487f; --series-6: #128a1c; --series-7: #6a4ce2; --series-8: #dc4243;
        }
        :root[data-theme="dark"] {
            color-scheme: dark;
            --text: #efe4d2; --text-soft: #c2b49a; --surface: #211b15; --line: #3a2f24; --accent: #f0712f;
            --good: #6cc08a; --warn: #e6bb63; --bad: #f0795a;
            --series-1: #3987e5; --series-2: #d95926; --series-3: #199e70; --series-4: #c98500;
            --series-5: #d55181; --series-6: #0ca30c; --series-7: #9085e9; --series-8: #e66767;
        }
        @media (prefers-color-scheme: dark) {
            :root:not([data-theme]) {
                color-scheme: dark;
                --text: #efe4d2; --text-soft: #c2b49a; --surface: #211b15; --line: #3a2f24; --accent: #f0712f;
                --good: #6cc08a; --warn: #e6bb63; --bad: #f0795a;
                --series-1: #3987e5; --series-2: #d95926; --series-3: #199e70; --series-4: #c98500;
                --series-5: #d55181; --series-6: #0ca30c; --series-7: #9085e9; --series-8: #e66767;
            }
        }
        *, ::before, ::after { box-sizing: border-box; }
        html { background: var(--surface); }
        body {
            margin: 0; padding: 1rem; color: var(--text); overflow-wrap: break-word;
            font: 15px/1.5 ui-sans-serif, system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
        }
        img, svg { max-width: 100%; }
        img, svg[viewBox] { height: auto; }
        a { color: var(--accent); }
        table { border-collapse: collapse; }
        th, td { padding: 0.4rem 0.6rem; border-bottom: 1px solid var(--line); text-align: left; }

        """;
}