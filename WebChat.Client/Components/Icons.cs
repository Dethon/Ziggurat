namespace WebChat.Client.Components;

// What an icon is made of, apart from the wrapper <Icon> puts round it. A filled glyph carries no
// stroke width; a stroked one carries the width it was drawn at, and 1.5 and 2 are not
// interchangeable — the empty state's bubble is a lighter line than the toast's cross on purpose.
public sealed record IconGlyph(string Body, string ViewBox = "0 0 24 24", double? StrokeWidth = null);

// Every icon this app draws, in one place. A cross appearing in four controls is one definition
// rather than four that happen to agree, and the whole set can be read at once. Nothing here says
// how big an icon is or what colour it takes — that belongs to the control it sits in.
public static class Icons
{
    // Filled, on a 24-unit grid. The composer's three keep the viewBoxes they were drawn at:
    // rescaling their path data by hand to match the others would be a transcription error waiting
    // to happen, and the viewBox costs nothing.

    public static readonly IconGlyph Close = Filled(
        "M19 6.41 17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12Z");

    public static readonly IconGlyph Question = Filled(
        "M11 18h2v-2h-2Zm1-12a4 4 0 0 0-4 4h2a2 2 0 1 1 4 0c0 2-3 1.75-3 5h2c0-2.25 3-2.5 3-5a4 4 0 0 0-4-4Z");

    public static readonly IconGlyph Check = Filled("M9 16.17 4.83 12l-1.42 1.41L9 19 21 7l-1.41-1.41Z");

    public static readonly IconGlyph Archive = Filled(
        "M20.54 5.23 19.15 3.55C18.88 3.21 18.47 3 18 3H6c-.47 0-.88.21-1.15.55L3.46 5.23C3.17 5.57 3 6.02 "
        + "3 6.5V19c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2V6.5c0-.48-.17-.93-.46-1.27ZM12 17.5 6.5 12H10v-2h4v2h3.5ZM5.12 "
        + "5l.81-1h12l.94 1Z");

    // Archive's box with its arrow turned up, so the two read as one pair.
    public static readonly IconGlyph Unarchive = Filled(
        "M20.54 5.23 19.15 3.55C18.88 3.21 18.47 3 18 3H6c-.47 0-.88.21-1.15.55L3.46 5.23C3.17 5.57 3 6.02 "
        + "3 6.5V19c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2V6.5c0-.48-.17-.93-.46-1.27ZM12 9.5 17.5 15H14v2h-4v-2H6.5ZM5.12 "
        + "5l.81-1h12l.94 1Z");

    public static readonly IconGlyph Trash = Filled(
        "M7 21q-.825 0-1.412-.587Q5 19.825 5 19V6H4V4h5V3h6v1h5v2h-1v13q0 .825-.587 1.413Q17.825 21 17 "
        + "21Zm10-15H7v13h10ZM9 17h2V8H9Zm4 0h2V8h-2ZM7 6v13Z");

    public static readonly IconGlyph Gear = Filled(
        "M19.14 12.94c.04-.3.06-.61.06-.94s-.02-.64-.07-.94l2.03-1.58c.18-.14.23-.41.12-.61l-1.92-3.32c-.12-.22-.37-.29-.59-.22l-2.39.96c-.5-.38-1.03-.7-1.62-.94l-.36-2.54A.48.48 "
        + "0 0 0 13.9 2h-3.84c-.24 0-.43.17-.47.41l-.36 2.54c-.59.24-1.13.57-1.62.94l-2.39-.96c-.22-.08-.47 "
        + "0-.59.22L2.71 8.47c-.12.21-.08.47.12.61l2.03 1.58c-.05.3-.09.63-.09.94s.02.64.07.94l-2.03 "
        + "1.58c-.18.14-.23.41-.12.61l1.92 3.32c.12.22.37.29.59.22l2.39-.96c.5.38 1.03.7 1.62.94l.36 "
        + "2.54c.05.24.24.41.48.41h3.84c.24 0 .44-.17.47-.41l.36-2.54c.59-.24 1.13-.56 1.62-.94l2.39.96c.22.08.47 "
        + "0 .59-.22l1.92-3.32c.12-.22.07-.47-.12-.61ZM12 15.6A3.6 3.6 0 1 1 12 8.4a3.6 3.6 0 0 1 0 7.2Z");

    // The household: the admin area's entry, offered to its owners.
    public static readonly IconGlyph House = Filled("M10 20v-6h4v6h5v-8h3L12 3 2 12h3v8Z");

    // Lemonade's own mark — the lemon body and the leaf from its logo.svg, on the 32-unit grid it
    // was drawn on and in its own colours, so a person who knows the app recognises it. The glow
    // filters are left out; at 14px they were only blur. The gradient ids carry the wrapper's
    // per-instance token: a paint server is found by id across the whole document, so two lemons
    // on one page with the same ids share one definition, and the one whose definition is removed
    // when the list closes loses its colour.
    public static readonly IconGlyph Lemon = new(
        """
        <defs>
          <linearGradient id="lemonade-leaf-__icon__" x1="2" y1="5" x2="14.09" y2="5" gradientUnits="userSpaceOnUse">
            <stop stop-color="#80A338" />
            <stop offset="1" stop-color="#B3D745" />
          </linearGradient>
          <radialGradient id="lemonade-body-__icon__" cx="0" cy="0" r="1" gradientUnits="userSpaceOnUse"
                          gradientTransform="translate(21.2 10.57) rotate(115.15) scale(17.63 14.92)">
            <stop stop-color="#FFFB98" />
            <stop offset=".5" stop-color="#FFD84C" />
            <stop offset="1" stop-color="#E6B534" />
          </radialGradient>
          <radialGradient id="lemonade-underside-__icon__" cx="0" cy="0" r="1" gradientUnits="userSpaceOnUse"
                          gradientTransform="translate(14.62 4.97) rotate(69.33) scale(26.75 22.64)">
            <stop offset=".52" stop-color="#FFDE67" stop-opacity="0" />
            <stop offset=".74" stop-color="#FFA457" stop-opacity=".2" />
            <stop offset=".89" stop-color="#D5676D" stop-opacity=".75" />
            <stop offset=".92" stop-color="#E88257" />
            <stop offset="1" stop-color="#F49754" />
          </radialGradient>
        </defs>
        <path d="M7.036 2.492 2 5.01c.826 2.336 3.525 3.525 6.043 2.518l6.043-2.518C13.26 2.663 9.85 1.177 7.036 2.492Z"
              fill="url(#lemonade-leaf-__icon__)" />
        <path d="M14.924 4.6C9.52 6.507 6.69 12.45 8.592 17.87l1.252 3.558c1.404 3.99 4.987 6.583 8.93 6.908.742.058 1.438.384 1.994.884.8.721 1.948.989 3.027.605 1.078-.384 1.809-1.314 1.983-2.373.116-.744.452-1.419.997-1.942 2.864-2.745 4.035-7.013 2.632-11.002l-1.252-3.559C26.253 5.518 20.327 2.68 14.924 4.6Z"
              fill="url(#lemonade-body-__icon__)" />
        <path d="M14.924 4.6C9.52 6.507 6.69 12.45 8.592 17.87l1.252 3.558c1.404 3.99 4.987 6.583 8.93 6.908.742.058 1.438.384 1.994.884.8.721 1.948.989 3.027.605 1.078-.384 1.809-1.314 1.983-2.373.116-.744.452-1.419.997-1.942 2.864-2.745 4.035-7.013 2.632-11.002l-1.252-3.559C26.253 5.518 20.327 2.68 14.924 4.6Z"
              fill="url(#lemonade-underside-__icon__)" />
        """,
        "0 0 32 32");

    // Points right when shut and is turned by CSS when open, so a toggle is one drawing rather than
    // two that have to agree about weight.
    public static readonly IconGlyph Triangle = Filled("M9 6l6 6-6 6Z");

    public static readonly IconGlyph CaretDown = Filled("M7 10h10l-5 5Z");

    public static readonly IconGlyph ChevronUp = Filled("M12 10.8 7.4 15.4 6 14l6-6 6 6-1.4 1.4Z");

    public static readonly IconGlyph ChevronDown = Filled("M12 13.2 16.6 8.6 18 10l-6 6-6-6 1.4-1.4Z");

    public static readonly IconGlyph Lock = Filled(
        "M6 22q-.825 0-1.412-.587Q4 20.825 4 20V10q0-.825.588-1.412Q5.175 8 6 8h1V6q0-2.075 1.463-3.538Q9.925 "
        + "1 12 1t3.538 1.462Q17 3.925 17 6v2h1q.825 0 1.413.588Q20 9.175 20 10v10q0 .825-.587 1.413Q18.825 22 18 "
        + "22Zm6-5q.825 0 1.413-.587Q14 15.825 14 15t-.587-1.413Q12.825 13 12 13t-1.412.587Q10 14.175 10 15t.588 "
        + "1.413Q11.175 17 12 17ZM9 8h6V6q0-1.25-.875-2.125T12 3q-1.25 0-2.125.875T9 6Z");

    // A grid of nine: a built app in the space switcher, beside a chat space's colour dot.
    public static readonly IconGlyph Apps = Filled(
        "M4 8h4V4H4Zm6 12h4v-4h-4Zm-6 0h4v-4H4Zm0-6h4v-4H4Zm6 0h4v-4h-4Zm6-10v4h4V4Zm-6 4h4V4h-4Zm6 6h4v-4h-4Zm0 6h4v-4h-4Z");

    // Two people: a conversation the household shares, beside Lock for one that is its owner's alone.
    public static readonly IconGlyph People = Filled(
        "M16 11c1.66 0 2.99-1.34 2.99-3S17.66 5 16 5s-3 1.34-3 3 1.34 3 3 3Zm-8 0c1.66 0 2.99-1.34 2.99-3S9.66 5 "
        + "8 5 5 6.34 5 8s1.34 3 3 3Zm0 2c-2.33 0-7 1.17-7 3.5V19h14v-2.5c0-2.33-4.67-3.5-7-3.5Zm8 0c-.29 0-.62.02"
        + "-.97.05 1.16.84 1.97 1.97 1.97 3.45V19h6v-2.5c0-2.33-4.67-3.5-7-3.5Z");

    public static readonly IconGlyph Microphone = Filled(
        "M12 14q-1.25 0-2.125-.875T9 11V5q0-1.25.875-2.125T12 2q1.25 0 2.125.875T15 5v6q0 1.25-.875 2.125T12 "
        + "14Zm-1 7v-3.075q-2.6-.35-4.3-2.325T5 11h2q0 2.075 1.463 3.537T12 16q2.075 0 3.538-1.463T17 11h2q0 "
        + "2.625-1.7 4.6T13 17.925V21h-2Z");

    // Voice mode: sound, where the microphone beside it means a recording.
    public static readonly IconGlyph Waveform = Filled(
        "M7 18h2V6H7v12Zm4 4h2V2h-2v20Zm-8-8h2v-4H3v4Zm12 4h2V6h-2v12Zm4-8v4h2v-4h-2Z");

    public static readonly IconGlyph Sync = Filled(
        "M12 4V1L8 5l4 4V6a6 6 0 0 1 5.3 8.8l1.46 1.46A8 8 0 0 0 12 4Zm0 14a6 6 0 0 1-5.3-8.8L5.24 7.74A8 8 0 0 0 "
        + "12 20v3l4-4-4-4Z");

    // A ringing timer's alert.
    public static readonly IconGlyph Bell = Filled(
        "M12 22a2 2 0 0 0 2-2h-4a2 2 0 0 0 2 2Zm6-6v-5c0-3.07-1.64-5.64-4.5-6.32V4a1.5 1.5 0 0 0-3 0v.68C7.63 "
        + "5.36 6 7.92 6 11v5l-2 2v1h16v-1l-2-2Z");

    // Approvals skipped: on without stopping, beside the menu's gear.
    public static readonly IconGlyph SkipAhead = Filled("M4 18l8.5-6L4 6Zm9-12v12l8.5-6Z");

    public static readonly IconGlyph Ring = Filled(
        "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm0 18a8 8 0 1 1 0-16 8 8 0 0 1 0 16Z");

    public static readonly IconGlyph PaperPlane = Filled(
        "M476 3.2 12.5 270.6c-18.1 10.4-15.8 35.6 2.2 43.2L121 358.4l287.3-253.2c5.5-4.9 13.3 2.6 8.6 8.3L176 "
        + "407v80.5c0 23.6 28.5 32.9 42.5 15.8L282 426l124.6 52.2c14.2 6 30.4-2.9 33-18.2l72-432C515 7.8 493.3-6.8 "
        + "476 3.2Z",
        "-81 -81 674 674");

    public static readonly IconGlyph Paperclip = Filled(
        "M364.2 83.8c-24.4-24.4-64-24.4-88.4 0l-184 184c-42.1 42.1-42.1 110.3 0 152.4s110.3 42.1 152.4 0l152-152c10.9-10.9 "
        + "28.7-10.9 39.6 0s10.9 28.7 0 39.6l-152 152c-64 64-167.6 64-231.6 0s-64-167.6 0-231.6l184-184c46.3-46.3 "
        + "121.3-46.3 167.6 0s46.3 121.3 0 167.6l-176 176c-28.6 28.6-75 28.6-103.6 0s-28.6-75 0-103.6l144-144c10.9-10.9 "
        + "28.7-10.9 39.6 0s10.9 28.7 0 39.6l-144 144c-6.7 6.7-6.7 17.7 0 24.4s17.7 6.7 24.4 0l176-176c24.4-24.4 "
        + "24.4-64 0-88.4z",
        "-104 -69 656 656");

    // A filled square reads heavier than an outline of the same width, so this one is drawn a little
    // under the size of the plane it stands in for. The viewBox is the inset.
    public static readonly IconGlyph Square = Filled("M8 6h8q2 0 2 2v8q0 2-2 2H8q-2 0-2-2V8q0-2 2-2Z", "2.9 2.9 18.2 18.2");

    // Stroked, on the same 24-unit grid. These came from a different set than the filled ones and
    // are kept apart on purpose: mixing a filled and a stroked icon inside one control looks like a
    // rendering bug rather than a choice.

    public static readonly IconGlyph CloseStroked = Stroked(
        """<line x1="18" y1="6" x2="6" y2="18" /><line x1="6" y1="6" x2="18" y2="18" />""");

    public static readonly IconGlyph CheckStroked = Stroked("""<polyline points="20 6 9 17 4 12" />""");

    public static readonly IconGlyph Copy = Stroked(
        """<rect x="9" y="9" width="13" height="13" rx="2" ry="2" /><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1" />""");

    public static readonly IconGlyph Retry = Stroked(
        """<polyline points="23 4 23 10 17 10" /><path d="M20.49 15a9 9 0 1 1-2.12-9.36L23 10" />""");

    // A slot's versions, flipped one way or the other.
    public static readonly IconGlyph ChevronLeft = Stroked("""<polyline points="15 18 9 12 15 6" />""");

    public static readonly IconGlyph ChevronRight = Stroked("""<polyline points="9 18 15 12 9 6" />""");

    // A bubble's actions menu.
    public static readonly IconGlyph Pencil = Stroked(
        """<path d="M12 20h9" /><path d="M16.5 3.5a2.121 2.121 0 0 1 3 3L7 19l-4 1 1-4Z" />""");

    // Stroked to sit beside a queue chip's stroked actions; the composer's filled controls keep the filled
    // one.
    public static readonly IconGlyph PaperclipStroked = Stroked(
        """<path d="M21.44 11.05l-9.19 9.19a6 6 0 0 1-8.49-8.49l9.19-9.19a4 4 0 0 1 5.66 5.66l-9.2 9.19a2 2 0 0 1-2.83-2.83l8.49-8.48" />""");

    // A queued message's Steer now: a turn taken, the reply sent another way.
    public static readonly IconGlyph Steer = Stroked(
        """<polyline points="15 14 20 9 15 4" /><path d="M4 20v-7a4 4 0 0 1 4-4h12" />""");

    public static readonly IconGlyph More = Stroked(
        """<circle cx="5" cy="12" r="1" /><circle cx="12" cy="12" r="1" /><circle cx="19" cy="12" r="1" />""");

    public static readonly IconGlyph Fork = Stroked(
        """<circle cx="6" cy="5" r="2" /><circle cx="6" cy="19" r="2" /><circle cx="18" cy="7" r="2" /><path d="M6 7v10" /><path d="M18 9a6 6 0 0 1-6 6H6" />""");

    public static readonly IconGlyph TrashStroked = Stroked(
        """<polyline points="3 6 5 6 21 6" /><path d="M19 6l-1 14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2L5 6" /><path d="M10 11v6" /><path d="M14 11v6" /><path d="M9 6V4a1 1 0 0 1 1-1h4a1 1 0 0 1 1 1v2" />""");

    // The household and the person's own account, beside Sun and Moon in the phone's menu.
    public static readonly IconGlyph HouseStroked = Stroked(
        """<path d="M3 10l9-7 9 7v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z" /><polyline points="9 22 9 13 15 13 15 22" />""");

    public static readonly IconGlyph PersonStroked = Stroked(
        """<path d="M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2" /><circle cx="12" cy="7" r="4" />""");

    public static readonly IconGlyph Sun = Stroked(
        """
        <circle cx="12" cy="12" r="5" />
        <line x1="12" y1="1" x2="12" y2="3" /><line x1="12" y1="21" x2="12" y2="23" />
        <line x1="4.22" y1="4.22" x2="5.64" y2="5.64" /><line x1="18.36" y1="18.36" x2="19.78" y2="19.78" />
        <line x1="1" y1="12" x2="3" y2="12" /><line x1="21" y1="12" x2="23" y2="12" />
        <line x1="4.22" y1="19.78" x2="5.64" y2="18.36" /><line x1="18.36" y1="5.64" x2="19.78" y2="4.22" />
        """);

    public static readonly IconGlyph Moon = Stroked("""<path d="M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z" />""");

    // The empty chat's "Capabilities" suggestion: what the assistant can do, as a spark.
    public static readonly IconGlyph Sparkles = Stroked(
        """
        <path d="M9.94 15.5A2 2 0 0 0 8.5 14.06l-6.14-1.58a.5.5 0 0 1 0-.96L8.5 9.94A2 2 0 0 0 9.94 8.5l1.58-6.14a.5.5 0 0 1 .96 0l1.58 6.14a2 2 0 0 0 1.44 1.44l6.14 1.58a.5.5 0 0 1 0 .96l-6.14 1.58a2 2 0 0 0-1.44 1.44l-1.58 6.14a.5.5 0 0 1-.96 0Z" />
        <path d="M20 3v4" /><path d="M22 5h-4" /><path d="M4 17v2" /><path d="M5 18H3" />
        """);

    // Drawn a line lighter than the rest, because it is an illustration filling the empty chat
    // rather than a control someone has to find.
    public static readonly IconGlyph ChatBubble = Stroked(
        """
        <path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z" />
        <circle cx="9" cy="10" r="1" fill="currentColor" />
        <circle cx="12" cy="10" r="1" fill="currentColor" />
        <circle cx="15" cy="10" r="1" fill="currentColor" />
        """,
        1.5);

    // A side chat: one bubble beside another.
    public static readonly IconGlyph SideChat = Stroked(
        """<path d="M14 9a2 2 0 0 1-2 2H6l-4 4V4a2 2 0 0 1 2-2h8a2 2 0 0 1 2 2z" /><path d="M18 9h2a2 2 0 0 1 2 2v11l-4-4h-6a2 2 0 0 1-2-2v-1" />""");

    // A reply's activity: a tool call, a command run on a machine, a thought, words said on the way, and
    // how a call came out.
    public static readonly IconGlyph Wrench = Stroked(
        """<path d="M14.7 6.3a1 1 0 0 0 0 1.4l1.6 1.6a1 1 0 0 0 1.4 0l3.77-3.77a6 6 0 0 1-7.94 7.94l-6.91 6.91a2.12 2.12 0 0 1-3-3l6.91-6.91a6 6 0 0 1 7.94-7.94l-3.76 3.76z" />""");

    public static readonly IconGlyph Terminal = Stroked(
        """<polyline points="4 17 10 11 4 5" /><line x1="12" y1="19" x2="20" y2="19" />""");

    public static readonly IconGlyph Lightbulb = Stroked(
        """<path d="M15 14c.2-1 .7-1.7 1.5-2.5 1-.9 1.5-2.2 1.5-3.5A6 6 0 0 0 6 8c0 1 .2 2.2 1.5 3.5.7.7 1.3 1.5 1.5 2.5" /><path d="M9 18h6" /><path d="M10 22h4" />""");

    // What came before, folded to a line: the conversation summarised (CompactionDivider).
    public static readonly IconGlyph Fold = Stroked(
        """<path d="M12 2v6" /><path d="m15 5-3 3-3-3" /><path d="M12 22v-6" /><path d="m15 19-3-3-3 3" /><path d="M4 12h2" /><path d="M9 12h2" /><path d="M13 12h2" /><path d="M18 12h2" />""");

    public static readonly IconGlyph Note = Stroked(
        """<path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z" />""");

    public static readonly IconGlyph AlertCircle = Stroked(
        """<circle cx="12" cy="12" r="10" /><line x1="12" y1="8" x2="12" y2="12" /><line x1="12" y1="16" x2="12.01" y2="16" />""");

    public static readonly IconGlyph Ban = Stroked(
        """<circle cx="12" cy="12" r="10" /><line x1="4.93" y1="4.93" x2="19.07" y2="19.07" />""");

    // A picture opened in place, and kept.
    public static readonly IconGlyph Expand = Stroked(
        """<polyline points="15 3 21 3 21 9" /><polyline points="9 21 3 21 3 15" /><line x1="21" y1="3" x2="14" y2="10" /><line x1="3" y1="21" x2="10" y2="14" />""");

    // A call that showed the model a picture, named in a folded title.
    public static readonly IconGlyph Image = Stroked(
        """<rect x="3" y="3" width="18" height="18" rx="2" ry="2" /><circle cx="8.5" cy="8.5" r="1.5" /><polyline points="21 15 16 10 5 21" />""");

    // A call that showed the model a clip of a video it read.
    public static readonly IconGlyph Video = Stroked(
        """<polygon points="23 7 16 12 23 17 23 7" /><rect x="1" y="5" width="15" height="14" rx="2" ry="2" />""");

    // A sound's waveform: bars of differing height.
    public static readonly IconGlyph Audio = Stroked(
        """<path d="M2 10v3" /><path d="M6 6v11" /><path d="M10 3v18" /><path d="M14 8v7" /><path d="M18 5v13" /><path d="M22 10v3" />""");

    // A page with its corner turned down and lines of text: a document the model read.
    public static readonly IconGlyph Document = Stroked(
        """<path d="M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z" /><polyline points="14 2 14 8 20 8" /><line x1="8" y1="13" x2="16" y2="13" /><line x1="8" y1="17" x2="16" y2="17" />""");

    public static readonly IconGlyph Download = Stroked(
        """<path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4" /><polyline points="7 10 12 15 17 10" /><line x1="12" y1="15" x2="12" y2="3" />""");

    // The admin area's sections, beside HouseStroked and Sparkles in its menu.
    public static readonly IconGlyph PeopleStroked = Stroked(
        """<path d="M17 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2" /><circle cx="9" cy="7" r="4" /><path d="M23 21v-2a4 4 0 0 0-3-3.87" /><path d="M16 3.13a4 4 0 0 1 0 7.75" />""");

    public static readonly IconGlyph Layers = Stroked(
        """<polygon points="12 2 2 7 12 12 22 7 12 2" /><polyline points="2 17 12 22 22 17" /><polyline points="2 12 12 17 22 12" />""");

    public static readonly IconGlyph Bars = Stroked(
        """<line x1="18" y1="20" x2="18" y2="10" /><line x1="12" y1="20" x2="12" y2="4" /><line x1="6" y1="20" x2="6" y2="14" />""");

    public static readonly IconGlyph Switch = Stroked(
        """<rect x="1" y="5" width="22" height="14" rx="7" ry="7" /><circle cx="16" cy="12" r="3" />""");

    public static readonly IconGlyph AppsStroked = Stroked(
        """<rect x="3" y="3" width="7" height="7" rx="1" /><rect x="14" y="3" width="7" height="7" rx="1" /><rect x="14" y="14" width="7" height="7" rx="1" /><rect x="3" y="14" width="7" height="7" rx="1" />""");

    public static readonly IconGlyph Key = Stroked(
        """<path d="M21 2l-2 2m-7.61 7.61a5.5 5.5 0 1 1-7.778 7.778 5.5 5.5 0 0 1 7.777-7.777zm0 0L15.5 7.5m0 0l3 3L22 7l-3-3m-3.5 3.5L19 4" />""");

    public static readonly IconGlyph Server = Stroked(
        """<rect x="2" y="2" width="20" height="8" rx="2" ry="2" /><rect x="2" y="14" width="20" height="8" rx="2" ry="2" /><line x1="6" y1="6" x2="6.01" y2="6" /><line x1="6" y1="18" x2="6.01" y2="18" />""");

    private static IconGlyph Filled(string body, string viewBox = "0 0 24 24") =>
        new($"""<path d="{body}" />""", viewBox);

    private static IconGlyph Stroked(string body, double width = 2) =>
        new(body, StrokeWidth: width);
}