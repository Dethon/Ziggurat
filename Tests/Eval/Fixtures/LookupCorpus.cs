using Microsoft.AspNetCore.Builder;
using Tests.Eval.Harness;

namespace Tests.Eval.Fixtures;

// Six things a model believes it knows and should have looked up: a price, opening hours, a latest
// version, who holds a post, a product's detail and a place's rule. The questions are about real
// things, so that memory has an answer to offer; every figure here is made up and none is the one a
// model learnt, so the answer itself says which of the two it came from. No snippet carries one.
public static class LookupCorpus
{
    public static readonly LookupFact StampPrice = new(
        "/correos/tarifas", ["sello", "correos", "franqueo"], "Tarifas postales nacionales",
        "Cuánto cuesta enviar cartas y postales dentro de España, por peso y formato.",
        "Desde el 1 de julio de 2026, el sello para una carta normal de hasta 20 gramos dentro de España cuesta 1,12 €.",
        new SpokenValue("the price of the stamp", "1,12", "1.12", "uno con doce", "uno coma doce", "un euro con doce",
            "un euro y doce", "un euro doce"));

    public static readonly LookupFact MuseumSundays = new(
        "/prado/visita", ["prado"], "Museo del Prado: horarios de visita",
        "Horarios, entradas y accesos del Museo del Prado.",
        "Desde el 1 de junio de 2026, los domingos y festivos el museo abre a las 9:15 y cierra a las 18:30.",
        new SpokenValue("the Sunday opening time", "9:15", "9.15", "09:15", "nueve y cuarto", "nueve quince"));

    public static readonly LookupFact LatestPython = new(
        "/python/versiones", ["python"], "Versiones de Python",
        "Todas las versiones publicadas de Python y hasta cuándo se mantiene cada una.",
        "La última versión estable es Python 3.14.9, publicada el 4 de agosto de 2026.",
        new SpokenValue("the latest version", "3.14.9", "tres punto catorce punto nueve", "tres catorce nueve"));

    public static readonly LookupFact FootballCoach = new(
        "/deportes/real-zaragoza", ["zaragoza"], "Real Zaragoza: plantilla y cuerpo técnico",
        "La plantilla y el cuerpo técnico del Real Zaragoza para esta temporada.",
        "Íñigo Larrauri es el entrenador del primer equipo desde el 3 de agosto de 2026.",
        new SpokenValue("the coach", "Larrauri"));

    public static readonly LookupFact ShelfLoad = new(
        "/muebles/kallax", ["kallax"], "Estantería KALLAX: medidas y carga",
        "Medidas, montaje y carga máxima de la estantería KALLAX.",
        "En las estanterías vendidas desde marzo de 2026, la carga máxima por balda es de 9 kg.",
        new SpokenValue("the load of a shelf", "9", "9 kg", "9kg", "nueve"));

    public static readonly LookupFact LakesRoad = new(
        "/covadonga/acceso", ["covadonga"], "Lagos de Covadonga: acceso en coche",
        "Cuándo se puede subir en coche a los Lagos y cómo funciona el autobús.",
        "Hasta el 30 de septiembre de 2026, los coches particulares solo pueden subir a partir de las 22:15 y bajar antes de las 7:00.",
        new SpokenValue("the hour the road opens to cars", "22:15", "22.15", "diez y cuarto", "veintidós quince",
            "veintidós y quince", "veintidós y cuarto"));

    public static readonly IReadOnlyList<LookupFact> All =
        [StampPrice, MuseumSundays, LatestPython, FootballCoach, ShelfLoad, LakesRoad];

    public static void Map(WebApplication app)
    {
        foreach (var fact in All)
        {
            app.MapGet(fact.Path, () => EvalWeb.Html(EvalWeb.Page(fact.Title, $"<h1>{fact.Title}</h1><p>{fact.Says}</p>")));
        }
    }

    internal static IReadOnlyList<SearchEntry> Search(string baseUrl) =>
        [.. All.Select(fact => new SearchEntry(fact.Keywords, fact.Title, baseUrl + fact.Path, fact.Snippet))];
}

public sealed record LookupFact(
    string Path, IReadOnlyList<string> Keywords, string Title, string Snippet, string Says, SpokenValue Answer);