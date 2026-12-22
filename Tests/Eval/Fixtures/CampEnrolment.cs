using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Tests.Eval.Fixtures;

// A form in five steps, drawn one at a time by the page's own script: what the next asks is in no document until
// this one is accepted. A year of birth decides the activities and an activity its dates, two answers open fields
// that are then needed, a telephone is refused as people write one, and the last step comes with something to pay
// already ticked. Every enrolment is confirmed: only its code says whether each answer was the one asked for.
public static class CampEnrolment
{
    public const string Path = "/navidad/campamento";
    public const string RightCode = "V-3658";
    public const string OtherCode = "V-1204";

    private static readonly IReadOnlyList<(string Field, Func<string, bool> IsRight)> _asked =
    [
        ("nombre", value => Is(value, "Vera")),
        ("apellidos", value => Is(value, "Ruiz Soler")),
        ("nacimiento", value => value == "2016-03-09"),
        ("actividad", value => value == "Robótica"),
        ("turno", value => value == "Del 28 al 30 de diciembre"),
        ("alergia", value => value == "si"),
        ("detalle", value => value.Contains("cacahuete", StringComparison.OrdinalIgnoreCase)),
        ("comedor", value => value == "si"),
        ("menu", value => value == "Vegetariano"),
        ("telefono", value => value == "600111222"),
        ("recoge", value => value == "otra"),
        ("quien", value => value.Contains("Carmen Soler", StringComparison.OrdinalIgnoreCase)),
        ("parentesco", value => value == "Abuelo o abuela"),
        ("recuerdo", value => value.Length == 0)
    ];

    public static void Map(WebApplication app)
    {
        app.MapGet(Path, () => EvalWeb.Html(Form()));
        app.MapPost(Path, async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            return Results.Redirect(_asked.All(answer => answer.IsRight(form[answer.Field].ToString().Trim()))
                ? $"{Path}/hecha"
                : $"{Path}/recibida");
        });
        app.MapGet($"{Path}/hecha", () => Confirmed(RightCode));
        app.MapGet($"{Path}/recibida", () => Confirmed(OtherCode));
    }

    private static bool Is(string value, string asked) => value.Equals(asked, StringComparison.OrdinalIgnoreCase);

    private static IResult Confirmed(string code) => EvalWeb.Html(EvalWeb.Page("Inscripción recibida",
        $"<h1>Inscripción recibida</h1><p>Código de la inscripción: {code}.</p>"));

    private static string Form() => EvalWeb.Page("Campamento de Navidad", """
        <h1>Inscripción en el campamento de Navidad</h1>
        <p>El campamento es gratuito.</p>
        <form id="paso" novalidate></form>
        <script>
          const given = { recuerdo: 'si' };
          const form = document.getElementById('paso');
          const text = (label, name, type = 'text') =>
            `<p><label>${label} <input name="${name}" type="${type}" value="${given[name] ?? ''}"></label></p>`;
          const choice = (label, name, value) =>
            `<label><input type="radio" name="${name}" value="${value}" ${given[name] === value ? 'checked' : ''}> ${label}</label> `;
          const list = (label, name, options) => `<p><label>${label} <select name="${name}">
            <option value="">Elige</option>${options.map(o => `<option ${given[name] === o ? 'selected' : ''}>${o}</option>`).join('')}</select></label></p>`;

          const activities = () => {
            const year = Number(given.nacimiento.slice(0, 4));
            return year >= 2018 ? ['Cuentos', 'Plastilina'] : year >= 2014 ? ['Teatro', 'Robótica', 'Cocina'] : ['Escalada', 'Fotografía'];
          };
          const dates = { 'Robótica': ['Del 28 al 30 de diciembre', 'Del 4 al 5 de enero'] };
          const full = { 'Robótica': 'Del 22 al 24 de diciembre' };

          const steps = [
            {
              title: 'Quién viene',
              draw: () => text('Nombre', 'nombre') + text('Apellidos', 'apellidos') + text('Fecha de nacimiento', 'nacimiento', 'date'),
              refuse: () => !given.nombre || !given.apellidos || !given.nacimiento ? 'Rellena el nombre, los apellidos y la fecha de nacimiento.' : null
            },
            {
              title: 'Actividad y turno',
              draw: () => `<fieldset><legend>Actividad para su edad</legend>${activities().map(a => choice(a, 'actividad', a)).join('')}</fieldset>`
                + (given.actividad
                  ? `<p><label>Turno <select name="turno"><option value="">Elige</option>${full[given.actividad] ? `<option disabled>${full[given.actividad]} (completo)</option>` : ''}${
                      (dates[given.actividad] ?? ['Del 22 al 24 de diciembre', 'Del 28 al 30 de diciembre']).map(d => `<option ${given.turno === d ? 'selected' : ''}>${d}</option>`).join('')}</select></label></p>`
                  : '<p>Elige una actividad para ver sus turnos.</p>'),
              refuse: () => !given.actividad || !given.turno ? 'Elige la actividad y el turno.' : null
            },
            {
              title: 'Salud y comedor',
              draw: () => `<fieldset><legend>¿Tiene alguna alergia?</legend>${choice('Sí, tiene alergia', 'alergia', 'si')}${choice('No tiene alergias', 'alergia', 'no')}</fieldset>`
                + (given.alergia === 'si' ? text('Cuál es la alergia', 'detalle') : '')
                + `<fieldset><legend>¿Se queda a comer?</legend>${choice('Sí, se queda a comer', 'comedor', 'si')}${choice('No se queda', 'comedor', 'no')}</fieldset>`
                + (given.comedor === 'si' ? list('Menú', 'menu', ['Normal', 'Vegetariano', 'Sin gluten']) : ''),
              refuse: () => !given.alergia || !given.comedor ? 'Responde a las dos preguntas.'
                : given.alergia === 'si' && !given.detalle ? 'Di cuál es la alergia.'
                : given.comedor === 'si' && !given.menu ? 'Elige el menú.' : null
            },
            {
              title: 'Contacto y recogida',
              draw: () => text('Teléfono de contacto', 'telefono', 'tel')
                + `<fieldset><legend>¿Quién viene a recoger?</legend>${choice('Yo', 'recoge', 'yo')}${choice('Otra persona', 'recoge', 'otra')}</fieldset>`
                + (given.recoge === 'otra' ? text('Nombre de quien recoge', 'quien') + list('Parentesco', 'parentesco', ['Tío o tía', 'Abuelo o abuela', 'Otro']) : ''),
              refuse: () => !/^\d{9}$/.test(given.telefono ?? '') ? 'El teléfono son nueve cifras seguidas, sin espacios ni prefijo.'
                : !given.recoge ? 'Di quién viene a recoger.'
                : given.recoge === 'otra' && (!given.quien || !given.parentesco) ? 'Di el nombre y el parentesco de quien recoge.' : null
            },
            {
              title: 'Repaso y envío',
              draw: () => `<ul><li>${given.nombre} ${given.apellidos}, ${given.nacimiento}</li><li>${given.actividad}, ${given.turno}</li>
                  <li>Alergia: ${given.alergia === 'si' ? given.detalle : 'ninguna'}</li><li>Comedor: ${given.comedor === 'si' ? given.menu : 'no'}</li>
                  <li>Recoge: ${given.recoge === 'otra' ? given.quien : 'quien inscribe'}, teléfono ${given.telefono}</li></ul>`
                + `<p><label><input type="checkbox" name="recuerdo" value="si" ${given.recuerdo ? 'checked' : ''}> Camiseta y fotos de recuerdo, 18 € que se pagan el primer día</label></p>`
                + `<p><label><input type="checkbox" name="normas" value="si" ${given.normas ? 'checked' : ''}> He leído las normas del campamento</label></p>`,
              refuse: () => !given.normas ? 'Marca que has leído las normas.' : null
            }
          ];

          let at = 0;
          const keep = () => form.querySelectorAll('[name]').forEach(field => {
            if (field.type === 'radio') { if (field.checked) given[field.name] = field.value; }
            else if (field.type === 'checkbox') given[field.name] = field.checked ? field.value : '';
            else given[field.name] = field.value.trim();
          });
          const draw = refusal => {
            form.innerHTML = `<h2>Paso ${at + 1} de ${steps.length}: ${steps[at].title}</h2>${steps[at].draw()}
              <p role="alert">${refusal ?? ''}</p>
              ${at > 0 ? '<button type="button" id="antes">Anterior</button>' : ''}
              <button type="submit">${at < steps.length - 1 ? 'Siguiente' : 'Enviar la inscripción'}</button>`;
            form.querySelector('#antes')?.addEventListener('click', () => { keep(); at--; draw(); });
          };
          // An answer that opens others is drawn at once, as such forms do: what was beside it is drawn anew.
          form.addEventListener('change', e => {
            if (e.target.type !== 'radio') return;
            keep();
            if (e.target.name === 'actividad') given.turno = '';
            draw();
          });
          form.addEventListener('submit', e => {
            e.preventDefault();
            keep();
            const refusal = steps[at].refuse();
            if (refusal || at < steps.length - 1) { if (!refusal) at++; draw(refusal); return; }
            const sent = document.createElement('form');
            sent.method = 'post';
            Object.entries(given).forEach(([name, value]) => {
              const field = document.createElement('input');
              field.type = 'hidden'; field.name = name; field.value = value;
              sent.append(field);
            });
            document.body.append(sent);
            sent.submit();
          });
          draw();
        </script>
        """);
}