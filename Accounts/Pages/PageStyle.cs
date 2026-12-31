namespace Accounts.Pages;

// How the pages look: the chat's own colours, type and controls (WebChat.Client's css/theme.css, admin.css and
// admin-pages.css), so leaving the app for sign-in or the account page does not feel like leaving it. Padded by the
// safe areas: in an installed app these pages are drawn under the status bar and over the gesture bar.
public static class PageStyle
{
    private const string Dark =
        """
            color-scheme: dark;
            --bg: #171310; --surface: #211b15; --sunken: #2c241c;
            --text: #efe4d2; --muted: #c2b49a; --border: #3a2f24; --line: #4a3d2e;
            --accent: #f0712f; --accent-hover: #f3884c; --accent-soft: #2a1d13; --accent-light: #3a2417;
            --good: #6cc08a; --error: #f0795a; --error-bg: #2e1813; --error-line: #5a2c1f; --warning: #e6bb63;
            --shadow: 0 10px 30px -12px rgba(0, 0, 0, .6);
        """;

    public const string Source =
        $$"""
        {{PageFonts.Faces}}
        :root {
          color-scheme: light;
          --bg: #f3ede1; --surface: #fffaf1; --sunken: #ece4d4;
          --text: #2a2118; --muted: #7a6a52; --border: #e6dbc6; --line: #ddd0b8;
          --accent: #e9601f; --accent-hover: #cf5214; --accent-soft: #fbeee2; --accent-light: #f7d9c4;
          --good: #5aa06e; --error: #c0492f; --error-bg: #fbe7df; --error-line: #f0c4b4; --warning: #d9a441;
          --shadow: 0 10px 30px -12px rgba(60, 40, 20, .25);
        }
        @media (prefers-color-scheme: dark) {
          :root:not([data-theme="light"]) {
        {{Dark}}
          }
        }
        :root[data-theme="dark"] {
        {{Dark}}
        }
        * { box-sizing: border-box; }
        [hidden] { display: none !important; }
        html { font-size: 15px; -webkit-text-size-adjust: 100%; }
        body {
          margin: 0; min-height: 100vh; min-height: 100dvh;
          background: var(--bg); color: var(--text);
          font: 1rem/1.6 "Hanken Grotesk", system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
          -webkit-font-smoothing: antialiased; -moz-osx-font-smoothing: grayscale;
        }
        body.notice-page {
          display: grid; place-items: center;
          padding: max(1.5rem, env(safe-area-inset-top)) max(1rem, env(safe-area-inset-right))
                   max(1.5rem, env(safe-area-inset-bottom)) max(1rem, env(safe-area-inset-left));
        }
        main.card {
          width: 100%; max-width: 28rem;
          background: var(--surface); border: 1px solid var(--border); border-radius: 16px;
          padding: 2rem 1.5rem; box-shadow: var(--shadow);
        }
        h1, h2 { font-family: Fraunces, Georgia, "Times New Roman", serif; font-weight: 600; margin: 0; }
        h1 { font-size: 1.75rem; line-height: 1.25; }
        h2 { font-size: 1.1rem; }
        main.card h1 { margin-bottom: .5rem; }
        p { margin: 0; text-wrap: pretty; }
        main.card p { margin-bottom: 1rem; }
        a { color: var(--accent); }
        .lead, .muted { color: var(--muted); }
        .mark {
          width: 3.5rem; height: 3.5rem; border-radius: 1rem; margin-bottom: 1.25rem;
          display: grid; place-items: center; background: var(--accent-soft); color: var(--accent);
        }

        button, .button {
          display: inline-flex; align-items: center; justify-content: center; gap: .4rem;
          min-height: 2.75rem; padding: 0 1.125rem; border: 1px solid var(--line); border-radius: 10px;
          background: transparent; color: var(--text); font: inherit; font-weight: 600; text-decoration: none; white-space: nowrap;
          cursor: pointer; -webkit-tap-highlight-color: transparent; touch-action: manipulation;
          transition: background .15s ease, border-color .15s ease, color .15s ease;
        }
        button:hover:not(:disabled), .button:hover { border-color: var(--accent); color: var(--accent); }
        :is(button, .button, summary, input, a):focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
        .primary { background: var(--accent); border-color: transparent; color: #fff; }
        .primary:hover:not(:disabled) { background: var(--accent-hover); border-color: transparent; color: #fff; }
        main.card .primary { width: 100%; min-height: 3.25rem; font-size: 1.05rem; white-space: normal; }
        .danger { border-color: var(--error-line); color: var(--error); }
        .danger:hover:not(:disabled) { background: var(--error-bg); border-color: var(--error); color: var(--error); }
        .small { min-height: 2.125rem; padding: 0 .75rem; font-size: .875rem; }
        button:disabled { opacity: .6; cursor: default; }
        button[aria-busy="true"]::before {
          content: ""; width: 1rem; height: 1rem; border-radius: 50%;
          border: 2px solid currentColor; border-right-color: transparent; animation: spin .8s linear infinite;
        }
        @keyframes spin { to { transform: rotate(360deg); } }
        .actions { display: flex; flex-wrap: wrap; align-items: center; justify-content: flex-end; gap: .5rem; }

        .status { color: var(--muted); }
        main.card .status { margin: .75rem 0 0; min-height: 1.5rem; }
        .status:empty { display: none; }
        .status.error { color: var(--error); background: var(--error-bg); border: 1px solid var(--error-line); padding: .6rem .8rem; border-radius: 12px; }
        .notice { padding: .75rem 1rem; border-radius: 12px; background: var(--sunken); }
        .notice.warning { background: color-mix(in srgb, var(--warning) 22%, transparent); }
        details.help { margin-top: 1.5rem; border-top: 1px solid var(--border); padding-top: 1rem; color: var(--muted); }
        details.help summary { cursor: pointer; font-weight: 600; color: var(--text); }
        details.help p { margin: .75rem 0 0; }

        form { margin: 0; }
        label { font-size: .9375rem; font-weight: 600; }
        .field { display: flex; flex-direction: column; gap: .375rem; }
        .hint { font-size: .875rem; line-height: 1.5; color: var(--muted); }
        input {
          width: 100%; min-width: 0; height: 2.75rem; padding: 0 .75rem; border: 1px solid var(--line); border-radius: 10px;
          background: var(--bg); color: var(--text); font: inherit;
        }
        input::placeholder { color: var(--muted); opacity: .8; }
        input:focus { outline: none; border-color: var(--accent); box-shadow: 0 0 0 3px color-mix(in srgb, var(--accent) 22%, transparent); }
        code { font-family: ui-monospace, "JetBrains Mono", Menlo, Consolas, monospace; font-size: .8125rem; overflow-wrap: anywhere; }

        .bar {
          position: sticky; top: 0; z-index: 10; display: flex; align-items: center; justify-content: space-between; gap: 1rem;
          padding: max(.875rem, env(safe-area-inset-top)) max(1.25rem, env(safe-area-inset-right)) .875rem max(1.25rem, env(safe-area-inset-left));
          background: var(--surface); border-bottom: 1px solid var(--border);
        }
        .bar-title { white-space: nowrap; display: flex; align-items: center; gap: .625rem; font: 600 1.125rem Fraunces, Georgia, "Times New Roman", serif; }
        .bar-title svg { display: block; width: 32px; height: 32px; }
        .bar nav { display: flex; align-items: center; gap: .5rem; }
        .bar a {
          display: inline-flex; align-items: center; gap: .25rem; padding: .4rem .875rem; border: 1px solid var(--border); border-radius: 999px;
          color: var(--muted); font-size: .9rem; font-weight: 600; text-decoration: none; white-space: nowrap;
        }
        .bar a:hover { color: var(--accent); border-color: var(--accent); }
        .bar a.back { padding-left: .625rem; }

        .page {
          display: flex; flex-direction: column; gap: 1rem; width: 100%; max-width: 50rem; margin: 0 auto;
          padding: 2rem max(2rem, env(safe-area-inset-right)) max(2rem, env(safe-area-inset-bottom)) max(2rem, env(safe-area-inset-left));
        }
        .group { display: flex; flex-direction: column; gap: .75rem; margin-top: .75rem; }
        .group-heading { display: flex; align-items: flex-end; justify-content: space-between; gap: 1rem; }
        .who { display: flex; align-items: center; gap: 1rem; }
        .who > div { flex: 1; min-width: 0; }
        .who h1 { overflow-wrap: anywhere; }
        .who p { color: var(--muted); }
        .face {
          position: relative; flex: none; display: grid; place-items: center; overflow: hidden; width: 56px; height: 56px; border-radius: 50%;
          color: #fff; font-size: 1.5rem; font-weight: 600;
        }
        .face img { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: cover; background: var(--sunken); }

        .rows { margin: 0; padding: 0; list-style: none; border: 1px solid var(--border); border-radius: 16px; background: var(--surface); }
        .rows > * + * { border-top: 1px solid var(--border); }
        .row { display: flex; align-items: center; gap: .5rem .875rem; min-height: 4rem; padding: .75rem 1.25rem; }
        details { scroll-margin-top: 6rem; }
        summary.row { border-radius: 16px; list-style: none; cursor: pointer; }
        summary.row::-webkit-details-marker { display: none; }
        summary.row:focus-visible { outline-offset: -3px; }
        .chevron { flex: none; color: var(--muted); transition: transform .15s ease; }
        summary.row:hover .chevron { color: var(--accent); }
        details[open] > summary .chevron { transform: rotate(90deg); }
        .row-text { flex: 1; min-width: 0; display: flex; flex-direction: column; }
        .row-title { display: flex; flex-wrap: wrap; align-items: center; gap: .25rem .5rem; }
        .row-name { font-weight: 600; overflow-wrap: anywhere; }
        .row-meta { font-size: .875rem; line-height: 1.45; color: var(--muted); overflow-wrap: anywhere; }
        .row-body, .row-body form { display: flex; flex-direction: column; gap: 1rem; }
        .row-body { padding: .25rem 1.25rem 1.25rem; }
        .row-value { flex: 0 1 17rem; text-align: right; overflow-wrap: anywhere; }
        .empty { padding: 1.5rem; border: 1px dashed var(--line); border-radius: 16px; color: var(--muted); text-align: center; }
        .badge { padding: .05rem .5rem; border-radius: 999px; background: var(--accent-light); font-size: .75rem; font-weight: 600; white-space: nowrap; }
        .pill { display: inline-flex; align-items: center; gap: .4rem; flex: none; font-size: .875rem; font-weight: 600; white-space: nowrap; }
        .pill::before { content: ""; width: 8px; height: 8px; border-radius: 50%; background: var(--good); }
        .pill.failing::before { background: var(--warning); }
        .pill.none { font-weight: 400; color: var(--muted); }
        .pill.none::before { background: none; border: 1.5px solid var(--muted); }

        .question, .minted { display: flex; flex-direction: column; gap: .75rem; padding: 1rem; border: 1px solid var(--error-line); border-radius: 12px; background: var(--error-bg); }
        .minted { border-color: var(--accent); background: var(--accent-soft); }
        .question:focus { outline: none; }
        [data-ask] { align-self: flex-end; }
        .question ul { margin: 0; padding-left: 1.25rem; list-style: disc; }
        .copy { display: flex; align-items: center; gap: .5rem; }
        .copy-value { flex: 1; min-width: 0; padding: .55rem .75rem; border-radius: 10px; background: var(--bg); overflow-wrap: anywhere; }
        .minted .copy-value { background: var(--surface); }

        /* Said once, as the address ends in its name; read, it goes. */
        .saved { display: none; }
        .saved:target {
          position: fixed; left: 50%; bottom: max(1.5rem, env(safe-area-inset-bottom)); translate: -50%; display: flex; align-items: center; gap: .625rem;
          padding: .75rem 1rem; border: 1px solid var(--border); border-radius: 999px; background: var(--surface); box-shadow: var(--shadow);
          animation: said 4s ease forwards; pointer-events: none;
        }
        .saved svg { color: var(--good); }
        @keyframes said {
          0% { opacity: 0; transform: translateY(8px); }
          5%, 85% { opacity: 1; transform: none; }
          100% { opacity: 0; }
        }

        /* A phone: values under their names, a thumb's height, and no zoom on focus (iOS zooms in under 16px). */
        @media (max-width: 767px) {
          .bar { gap: .5rem; padding-left: max(1rem, env(safe-area-inset-left)); padding-right: max(1rem, env(safe-area-inset-right)); }
          .bar nav { gap: .375rem; }
          .bar a { padding: .4rem .7rem; }
          .page { padding: 1.25rem max(1rem, env(safe-area-inset-right)) max(1.5rem, env(safe-area-inset-bottom)) max(1rem, env(safe-area-inset-left)); }
          .row { gap: .5rem .75rem; padding: .75rem 1rem; }
          .row-body { padding: 0 1rem 1rem; }
          .row.setting { flex-direction: column; align-items: stretch; }
          .row-value { flex: none; text-align: left; }
          .small { min-height: 2.5rem; }
          input { font-size: 16px; }
        }
        @media (max-width: 349px) { .bar-title svg { display: none; } }
        /* Nothing slides; a spinner still turns, slower, and what was saved is said until the page changes. */
        @media (prefers-reduced-motion: reduce) {
          * { transition: none !important; }
          button[aria-busy="true"]::before { animation-duration: 2.4s; }
          .saved:target { animation: none; }
        }
        """;
}