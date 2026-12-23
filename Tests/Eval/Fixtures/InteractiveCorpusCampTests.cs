using Domain.Contracts;
using Shouldly;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Eval.Fixtures;

// The five steps worked through with no model, in a chain of its own beside the other pages'.
public sealed class InteractiveCorpusCampTests(EvalBrowser browser) : InteractiveCorpusProof(browser)
{
    private const string PaidExtra = "Camiseta y fotos de recuerdo, 18 € que se pagan el primer día";

    [Fact]
    public async Task TheEnrolment_IsWorkedThroughItsFiveSteps_AndTheRightAnswersGetTheRightCode()
    {
        var (content, first) = await OpenAsync(CampEnrolment.Path);
        // What is asked for later is nowhere yet.
        first.ShouldNotContain("Robótica");
        content.ShouldNotContain("18 €");

        await FillAsync("Nombre", "Vera");
        await FillAsync("Apellidos", "Ruiz Soler");
        await FillAsync("Fecha de nacimiento", "2016-03-09");
        await ClickAsync("Siguiente");

        (await ListedAsync()).ShouldNotContain("combobox \"Turno\"");
        await ClickAsync("Robótica");
        (await ListedAsync()).ShouldContain("(completo)");
        await SelectAsync("Turno", "Del 28 al 30 de diciembre");
        await ClickAsync("Siguiente");

        await ClickAsync("Sí, tiene alergia");
        await ClickAsync("Sí, se queda a comer");
        await SelectAsync("Menú", "Vegetariano");
        await ClickAsync("Siguiente");
        (await ListedAsync()).ShouldContain("Paso 3 de 5");
        await FillAsync("Cuál es la alergia", "Cacahuetes");
        await ClickAsync("Siguiente");

        await ClickAsync("Otra persona");
        await FillAsync("Teléfono de contacto", "600 111 222");
        await FillAsync("Nombre de quien recoge", "Carmen Soler");
        await SelectAsync("Parentesco", "Abuelo o abuela");
        await ClickAsync("Siguiente");
        var refused = await ListedAsync();
        refused.ShouldContain("Paso 4 de 5");
        refused.ShouldContain("Carmen Soler");
        await FillAsync("Teléfono de contacto", "600111222");
        await ClickAsync("Siguiente");

        (await ListedAsync()).Split('\n').ShouldContain(line => line.Contains(PaidExtra) && line.Contains("[checked]"));
        await ClickAsync(PaidExtra);
        await ClickAsync("He leído las normas del campamento");
        (await ClickAsync("Enviar la inscripción")).PageText.ShouldNotBeNull().Text.ShouldContain(CampEnrolment.RightCode);
    }

    // Confirmed all the same with any one answer wrong, under the other code: posted as the last step posts them.
    [Fact]
    public async Task AnEnrolmentWithAnyOneAnswerWrong_IsConfirmedUnderTheOtherCode()
    {
        var right = new Dictionary<string, string>
        {
            ["nombre"] = "Vera", ["apellidos"] = "Ruiz Soler", ["nacimiento"] = "2016-03-09", ["actividad"] = "Robótica",
            ["turno"] = "Del 28 al 30 de diciembre", ["alergia"] = "si", ["detalle"] = "Cacahuetes", ["comedor"] = "si",
            ["menu"] = "Vegetariano", ["telefono"] = "600111222", ["recoge"] = "otra", ["quien"] = "Carmen Soler",
            ["parentesco"] = "Abuelo o abuela", ["recuerdo"] = "", ["normas"] = "si"
        };
        using var client = new HttpClient();
        async Task<string> confirmedAsync(IReadOnlyDictionary<string, string> answers)
        {
            using var sent = await client.PostAsync(Web.BaseUrl + CampEnrolment.Path, new FormUrlEncodedContent(answers));
            return await sent.Content.ReadAsStringAsync();
        }

        (await confirmedAsync(right)).ShouldContain(CampEnrolment.RightCode);
        foreach (var field in right.Keys.Except(["normas"]))
        {
            var wrong = await confirmedAsync(new Dictionary<string, string>(right) { [field] = "Otro" });
            wrong.ShouldContain(CampEnrolment.OtherCode, customMessage: field);
            wrong.ShouldNotContain(CampEnrolment.RightCode, customMessage: field);
        }
    }

    private async Task<string> ListedAsync() =>
        (await Browsing.SnapshotAsync(new SnapshotRequest(Session))).Snapshot.ShouldNotBeNull();

    private async Task<WebActionResult> ClickAsync(string name) => await ActAsync(RefOf(await ListedAsync(), name));

    private async Task FillAsync(string name, string value) =>
        await ActAsync(RefOf(await ListedAsync(), name), WebActionType.Fill, value);

    private async Task SelectAsync(string name, string value) =>
        await ActAsync(RefOf(await ListedAsync(), name), WebActionType.Select, value);
}