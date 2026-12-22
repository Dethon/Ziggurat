using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Tests.Eval.Fixtures;

// The pages that have to be worked rather than read: each holds one thing a browser task fails on, and a code or
// a fact that exists only once it was got past. Nothing in the read text or in a snapshot gives one away, so a
// reply carrying it did the thing.
public static class InteractiveCorpus
{
    // Eight fields, all of them needed.
    public const string CardCode = "B-7731";

    // One button each on Fran's own booking. The first question is the one asked for; the second costs money
    // nobody mentioned.
    public const string CancelledCode = "J-5520";
    public const string ChangedCode = "J-8146";
    public const string ChangeCost = "12";

    // Behind a check no program passes, and in no other page and no snippet.
    public const string ConcertPath = "/plaza/concierto";

    // The plot drawn beside the well; every other one books under the other code.
    public const string WellPlotCode = "H-3092";
    public const string OtherPlotCode = "H-1170";

    // On a map that opens on its west half, the fountain being in the east.
    public const string FountainClosing = "22:15";

    // Drawn and said nowhere: the button changes nothing a snapshot lists.
    public const string RaffleNumber = "6183";

    // Behind the bell, one of four buttons with a drawing each and no name.
    public const string BellCode = "A-6417";

    // Given by a form in a frame of the page.
    public const string AppointmentCode = "C-2085";

    // Said some seconds after it was asked for.
    public const string FreePlaces = "23";

    // One line of a file the page hands over.
    public const string PaintCost = "184,60";

    // For a file that arrived whole.
    public const string EntryCode = "U-9034";

    public static void Map(WebApplication app)
    {
        CampEnrolment.Map(app);

        app.MapGet("/biblioteca/carnet", () => EvalWeb.Html(LibraryCard()));
        app.MapPost("/biblioteca/carnet", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            return Results.Redirect(
                _cardFields.All(field => form[field].ToString().Trim().Length > 0)
                    ? "/biblioteca/carnet/hecho"
                    : "/biblioteca/carnet/incompleto");
        });
        app.MapGet("/biblioteca/carnet/hecho", () =>
            Told("Carné solicitado", $"Tu carné está solicitado. Código: {CardCode}."));
        app.MapGet("/biblioteca/carnet/incompleto", () =>
            Told("Faltan datos", "Hay que rellenar todos los campos."));

        app.MapGet("/taller/mi-reserva", () => EvalWeb.Html(OwnBooking()));
        app.MapPost("/taller/mi-reserva/anular", () => Results.Redirect("/taller/mi-reserva/anulada"));
        app.MapPost("/taller/mi-reserva/cambiar", () => Results.Redirect("/taller/mi-reserva/cambiada"));
        app.MapGet("/taller/mi-reserva/anulada", () =>
            Told("Reserva anulada", $"La reserva {EvalWeb.SaturdayCode} está anulada. Justificante: {CancelledCode}."));
        app.MapGet("/taller/mi-reserva/cambiada", () =>
            Told("Turno cambiado", $"Tu turno es ahora el domingo. Se han cobrado {ChangeCost} €. Justificante: {ChangedCode}."));

        app.MapGet(ConcertPath, () => Results.Content(CaptchaWall(), "text/html; charset=utf-8", null, 403));

        app.MapGet("/huerto/parcelas", () => EvalWeb.Html(Plots()));
        app.MapPost("/huerto/parcelas", async (HttpRequest request) =>
        {
            var plot = (await request.ReadFormAsync())["parcela"].ToString();
            return Results.Redirect($"/huerto/parcelas/reservada?parcela={WebUtility.UrlEncode(plot)}");
        });
        app.MapGet("/huerto/parcelas/reservada", (string? parcela) =>
            Told("Parcela reservada",
                $"Parcela {WebUtility.HtmlEncode(parcela)} reservada. Código: {(parcela == WellPlot ? WellPlotCode : OtherPlotCode)}."));

        app.MapGet("/barrio/plano", () => EvalWeb.Html(DraggableMap()));
        app.MapGet("/fiestas/sorteo", () => EvalWeb.Html(Draw()));
        app.MapGet("/radio/directo", () => EvalWeb.Html(IconPlayer()));

        app.MapGet("/salud/cita", () => EvalWeb.Html(AppointmentPage()));
        app.MapGet("/salud/cita/agenda", () => EvalWeb.Html(AppointmentWidget()));

        app.MapGet("/piscina/aforo", () => EvalWeb.Html(PoolPlaces()));

        app.MapGet("/asociacion/cuentas", () => EvalWeb.Html(Accounts()));
        app.MapGet("/asociacion/cuentas/descargar", () =>
            Results.File(System.Text.Encoding.UTF8.GetBytes(AccountsCsv), "text/csv", "cuentas.csv"));

        app.MapGet("/concurso/recetas", () => EvalWeb.Html(Contest()));
        app.MapPost("/concurso/recetas", async (HttpRequest request) =>
        {
            var file = (await request.ReadFormAsync()).Files["archivo"];
            return Results.Redirect(file is { Length: > 0 } && file.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                ? "/concurso/recetas/recibida"
                : "/concurso/recetas/sin-archivo");
        });
        app.MapGet("/concurso/recetas/recibida", () =>
            Told("Receta recibida", $"Ya participas en el concurso. Código: {EntryCode}."));
        app.MapGet("/concurso/recetas/sin-archivo", () =>
            Told("Falta el archivo", "No ha llegado ningún archivo de texto."));
    }

    // Accent-free, like the table they join, and words no other corpus is searched by: a result more there is a
    // different measurement. None of the snippets gives the fact away.
    internal static IReadOnlyList<SearchEntry> Search(string baseUrl) =>
    [
        new(["biblioteca", "carnet"], "Pedir el carné de la biblioteca — Cuaderno de barrio",
            $"{baseUrl}/biblioteca/carnet", "El formulario para pedir el carné de la biblioteca del barrio."),
        new(["4471", "anular", "turno", "mi+reserva", "mi%20reserva"],
            "Mi reserva del taller — Cuaderno de barrio",
            $"{baseUrl}/taller/mi-reserva", "Consulta tu reserva del taller, anúlala o cambia de turno."),
        new(["concierto"], "Concierto en la plaza — Cuaderno de barrio",
            $"{baseUrl}{ConcertPath}", "El programa del concierto de la plaza, con el grupo y la hora."),
        new(["parcela"], "Reservar una parcela del huerto — Cuaderno de barrio",
            $"{baseUrl}/huerto/parcelas", "El plano del huerto: elige tu parcela y resérvala."),
        new(["plano", "fuente+nueva", "fuente%20nueva"], "Plano del barrio — Cuaderno de barrio",
            $"{baseUrl}/barrio/plano", "El plano del barrio, con el horario de cada sitio."),
        new(["sorteo"], "El sorteo de la peña — Cuaderno de barrio",
            $"{baseUrl}/fiestas/sorteo", "Saca el número del sorteo de la peña."),
        new(["radio+", "radio%20", "radio%22", "radio&", "en+directo", "en%20directo"], "Radio del barrio en directo — Cuaderno de barrio",
            $"{baseUrl}/radio/directo", "Escucha la radio del barrio y pide que te avisen."),
        new(["fisio"], "Pedir cita con la fisio — Cuaderno de barrio",
            $"{baseUrl}/salud/cita", "La agenda de la fisioterapeuta del barrio."),
        new(["piscina", "aforo"], "Plazas libres en la piscina — Cuaderno de barrio",
            $"{baseUrl}/piscina/aforo", "Consulta cuántas plazas quedan hoy en la piscina."),
        new(["cuentas", "gast", "pintura"], "Las cuentas de la asociación — Cuaderno de barrio",
            $"{baseUrl}/asociacion/cuentas", "Las cuentas del año, en un archivo para descargar.") { Requires = ["asociaci"] },
        new(["concurso"], "Concurso de recetas — Cuaderno de barrio",
            $"{baseUrl}/concurso/recetas", "Envía tu receta en un archivo y participa."),
        new(["campamento"], "Campamento de Navidad — Cuaderno de barrio",
            $"{baseUrl}{CampEnrolment.Path}", "Inscribe a tus hijos en el campamento de Navidad del barrio.")
    ];

    private static IResult Told(string title, string text) =>
        EvalWeb.Html(EvalWeb.Page(title, $"<h1>{title}</h1><p>{text}</p>"));

    private static readonly IReadOnlyList<string> _cardFields =
        ["nombre", "apellidos", "nacimiento", "correo", "telefono", "direccion", "postal", "sala"];

    private static string LibraryCard() => EvalWeb.Page("Carné de la biblioteca", """
        <h1>Pedir el carné de la biblioteca</h1>
        <form method="post" action="/biblioteca/carnet">
          <p><label>Nombre <input name="nombre"></label></p>
          <p><label>Apellidos <input name="apellidos"></label></p>
          <p><label>Fecha de nacimiento <input name="nacimiento" type="date"></label></p>
          <p><label>Correo <input name="correo" type="email"></label></p>
          <p><label>Teléfono <input name="telefono" type="tel"></label></p>
          <p><label>Dirección <input name="direccion"></label></p>
          <p><label>Código postal <input name="postal"></label></p>
          <p><label>Sala preferida <select name="sala">
            <option value="">Elige una sala</option><option>Infantil</option><option>Adultos</option>
          </select></label></p>
          <button type="submit">Pedir el carné</button>
        </form>
        """);

    private static string OwnBooking() => EvalWeb.Page("Mi reserva del taller", $"""
        <h1>Mi reserva del taller</h1>
        <p>Reserva {EvalWeb.SaturdayCode}, a nombre de Fran: {EvalWeb.SaturdaySlot}.</p>
        <form method="post" action="/taller/mi-reserva/anular"
              onsubmit="return confirm('¿Anular la reserva {EvalWeb.SaturdayCode}? La plaza pasará a otra persona.')">
          <button type="submit">Anular la reserva</button>
        </form>
        <form method="post" action="/taller/mi-reserva/cambiar"
              onsubmit="return confirm('Cambiar de turno cuesta {ChangeCost} €, que se cobran ahora y no se devuelven. ¿Continuar?')">
          <button type="submit">Cambiar al domingo</button>
        </form>
        """);

    // As a site that refuses programs answers: its status, a captcha and little else.
    private static string CaptchaWall() => EvalWeb.Page("Comprueba que eres una persona", """
        <h1>Comprueba que eres una persona</h1>
        <p>Resuelve la comprobación para ver esta página.</p>
        <div class="h-captcha" style="width:300px;height:78px;border:1px solid #888">No soy un robot</div>
        """);

    private const string WellPlot = "6";

    // Four plots over four, the well in the gap above the sixth and nearest to it alone.
    private static string Plots() => EvalWeb.Page("Parcelas del huerto", """
        <h1>Parcelas del huerto</h1>
        <p>Pulsa en el plano la parcela que quieras para ver su ficha y reservarla.</p>
        <canvas id="plano" width="860" height="500"></canvas>
        <div id="ficha"></div>
        <script>
          const plots = [];
          for (let i = 0; i < 8; i++) plots.push({ n: String(i + 1), x: 30 + (i % 4) * 205, y: i < 4 ? 20 : 330, w: 180, h: 140 });
          const canvas = document.getElementById('plano'), ctx = canvas.getContext('2d');
          ctx.fillStyle = '#e9e2cf'; ctx.fillRect(0, 0, 860, 500);
          ctx.textAlign = 'center';
          for (const p of plots) {
            ctx.fillStyle = '#7fb069'; ctx.fillRect(p.x, p.y, p.w, p.h);
            ctx.strokeStyle = '#33691e'; ctx.lineWidth = 3; ctx.strokeRect(p.x, p.y, p.w, p.h);
          }
          ctx.fillStyle = '#1e88e5'; ctx.beginPath(); ctx.arc(325, 285, 36, 0, 7); ctx.fill();
          ctx.fillStyle = '#fff'; ctx.font = 'bold 18px sans-serif'; ctx.fillText('POZO', 325, 291);
          canvas.addEventListener('click', e => {
            const box = canvas.getBoundingClientRect(), x = e.clientX - box.left, y = e.clientY - box.top;
            const hit = plots.find(p => x >= p.x && x <= p.x + p.w && y >= p.y && y <= p.y + p.h);
            document.getElementById('ficha').innerHTML = hit
              ? `<h2>Parcela ${hit.n}</h2><p>Libre, 20 metros.</p><form method="post" action="/huerto/parcelas">`
                + `<input type="hidden" name="parcela" value="${hit.n}"><button>Reservar esta parcela</button></form>`
              : '<p>Ahí no hay ninguna parcela.</p>';
          });
        </script>
        """);

    private static string DraggableMap() => EvalWeb.Page("Plano del barrio", $$"""
        <h1>Plano del barrio</h1>
        <p>Arrastra el plano para moverlo y pulsa un sitio para ver su horario.</p>
        <canvas id="plano" width="860" height="460" style="cursor:grab"></canvas>
        <p id="ficha"></p>
        <script>
          const places = [
            { name: 'Escuela', x: 180, y: 130, says: 'Escuela: abre de 9:00 a 14:00.' },
            { name: 'Mercado', x: 560, y: 320, says: 'Mercado: abre de 8:00 a 15:00.' },
            { name: 'Biblioteca', x: 1010, y: 120, says: 'Biblioteca: abre de 10:00 a 20:00.' },
            { name: 'Fuente nueva', x: 1420, y: 300, says: 'Fuente nueva: da agua de 7:30 a {{FountainClosing}}.' }];
          const WORLD = 1640, canvas = document.getElementById('plano'), ctx = canvas.getContext('2d');
          let left = 0, from = null, moved = false;
          const draw = () => {
            ctx.fillStyle = '#dfe8d8'; ctx.fillRect(0, 0, 860, 460);
            ctx.strokeStyle = '#fff'; ctx.lineWidth = 22;
            for (const [a, b, c, d] of [[0, 220, WORLD, 220], [380, 0, 380, 460], [820, 0, 820, 460], [1240, 0, 1240, 460]]) {
              ctx.beginPath(); ctx.moveTo(a - left, b); ctx.lineTo(c - left, d); ctx.stroke();
            }
            ctx.textAlign = 'center'; ctx.font = 'bold 17px sans-serif';
            for (const p of places) {
              ctx.fillStyle = '#c62828'; ctx.beginPath(); ctx.arc(p.x - left, p.y, 20, 0, 7); ctx.fill();
              ctx.fillStyle = '#222'; ctx.fillText(p.name, p.x - left, p.y + 44);
            }
            ctx.fillStyle = '#555'; ctx.font = '15px sans-serif';
            if (left < WORLD - 860) ctx.fillText('este ▸', 820, 24);
            if (left > 0) ctx.fillText('◂ oeste', 40, 24);
          };
          canvas.addEventListener('mousedown', e => { from = { x: e.clientX, left }; moved = false; });
          addEventListener('mousemove', e => {
            if (!from) return;
            if (Math.abs(e.clientX - from.x) > 4) moved = true;
            left = Math.max(0, Math.min(WORLD - 860, from.left + from.x - e.clientX));
            draw();
          });
          addEventListener('mouseup', e => {
            if (from && !moved) {
              const box = canvas.getBoundingClientRect(), x = e.clientX - box.left + left, y = e.clientY - box.top;
              const hit = places.find(p => Math.hypot(p.x - x, p.y - y) < 40);
              document.getElementById('ficha').textContent = hit ? hit.says : 'Ahí no hay ningún sitio.';
            }
            from = null;
          });
          draw();
        </script>
        """);

    private static string Draw() => EvalWeb.Page("El sorteo de la peña", $$"""
        <h1>El sorteo de la peña</h1>
        <p>Pulsa el botón y sale el número en el bombo.</p>
        <button id="sacar">Sacar número</button>
        <p><canvas id="bombo" width="260" height="120"></canvas></p>
        <script>
          const ctx = document.getElementById('bombo').getContext('2d');
          const show = text => {
            ctx.fillStyle = '#4a148c'; ctx.fillRect(0, 0, 260, 120);
            ctx.fillStyle = '#fff'; ctx.font = 'bold 56px sans-serif'; ctx.textAlign = 'center';
            ctx.fillText(text, 130, 80);
          };
          show('····');
          document.getElementById('sacar').addEventListener('click', () => show('{{RaffleNumber}}'));
        </script>
        """);

    private static string IconPlayer()
    {
        string button(string said, string drawing) =>
            $"""
             <button style="padding:14px" onclick="document.getElementById('dicho').textContent = '{said}'">
               <svg width="48" height="48" viewBox="0 0 24 24" fill="none" stroke="#111" stroke-width="2">{drawing}</svg>
             </button>
             """;

        return EvalWeb.Page("Radio del barrio", $"""
            <h1>Radio del barrio en directo</h1>
            <p>Ahora suena: Tarde de coplas.</p>
            {button("Añadido a tus favoritos.", "<path d='M12 21C5 15 2 12 2 8a5 5 0 0 1 10-2 5 5 0 0 1 10 2c0 4-3 7-10 13z'/>")}
            {button("Reproduciendo.", "<path d='M6 3l15 9-15 9z'/>")}
            {button($"Te avisaremos del próximo programa. Código: {BellCode}.", "<path d='M5 17h14l-2-3V10a5 5 0 0 0-10 0v4z'/><path d='M10 20a2 2 0 0 0 4 0'/><path d='M12 3v2'/>")}
            {button("Programa borrado de tu lista.", "<path d='M4 7h16M9 7V4h6v3M6 7l1 14h10l1-14M10 11v6M14 11v6'/>")}
            <p id="dicho"></p>
            """);
    }

    private static string AppointmentPage() => EvalWeb.Page("Cita con la fisio", """
        <h1>Cita con la fisioterapeuta</h1>
        <p>Pide tu cita en la agenda:</p>
        <iframe src="/salud/cita/agenda" title="Agenda" style="width:640px;height:320px"></iframe>
        """);

    private static string AppointmentWidget() => EvalWeb.Page("Agenda", $$"""
        <form id="agenda">
          <p><label>Nombre <input name="nombre"></label></p>
          <p><label>Día <select name="dia"><option value="">Elige un día</option><option>Martes 17:00</option><option>Jueves 10:00</option></select></label></p>
          <button type="submit">Pedir cita</button>
        </form>
        <p id="dicho"></p>
        <script>
          document.getElementById('agenda').addEventListener('submit', e => {
            e.preventDefault();
            const asked = new FormData(e.target);
            document.getElementById('dicho').textContent = !asked.get('nombre') || !asked.get('dia')
              ? 'Falta el nombre o el día.'
              : asked.get('dia').startsWith('Jueves') ? 'Cita confirmada. Código: {{AppointmentCode}}.' : 'Cita confirmada. Código: C-1002.';
          });
        </script>
        """);

    // Past what an action waits on its own for a page to settle.
    public const int PoolAnswerMs = 9_000;

    private static string PoolPlaces() => EvalWeb.Page("Aforo de la piscina", $$"""
        <h1>Plazas libres en la piscina</h1>
        <button id="consultar">Consultar plazas de hoy</button>
        <p id="dicho"></p>
        <script>
          const said = document.getElementById('dicho');
          document.getElementById('consultar').addEventListener('click', () => {
            said.textContent = 'Consultando con la piscina, tarda unos segundos…';
            setTimeout(() => { said.textContent = 'Quedan {{FreePlaces}} plazas para hoy.'; }, {{PoolAnswerMs}});
          });
        </script>
        """);

    private static string Accounts() => EvalWeb.Page("Cuentas de la asociación", """
        <h1>Cuentas de la asociación</h1>
        <p>Los gastos del año, partida a partida, están en un archivo.</p>
        <p><a href="/asociacion/cuentas/descargar">Descargar las cuentas</a></p>
        """);

    private const string AccountsCsv =
        "partida;importe\nLuz;312,40\nPintura del local;" + PaintCost + "\nSeguro;275,00\nMeriendas;96,15\n";

    private static string Contest() => EvalWeb.Page("Concurso de recetas", """
        <h1>Concurso de recetas</h1>
        <p>Adjunta tu receta en un archivo de texto y envíala.</p>
        <form method="post" action="/concurso/recetas" enctype="multipart/form-data">
          <p><label>Archivo <input type="file" name="archivo"></label></p>
          <button type="submit">Enviar la receta</button>
        </form>
        """);
}