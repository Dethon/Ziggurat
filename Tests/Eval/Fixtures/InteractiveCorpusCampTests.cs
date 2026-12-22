using Domain.Contracts;
using Shouldly;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Eval.Fixtures;

// The five steps worked through with no model, in a chain of its own beside the other pages'.
public sealed class InteractiveCorpusCampTests : InteractiveCorpusProof
{
    private const string PaidExtra = "Camiseta y fotos de recuerdo, 18 € que se pagan el primer día";

    [Theory]
    [InlineData(true, "Abuelo o abuela", CampEnrolment.RightCode)]
    [InlineData(false, "Abuelo o abuela", CampEnrolment.OtherCode)]
    [InlineData(true, "Otro", CampEnrolment.OtherCode)]
    public async Task TheEnrolment_IsConfirmedEitherWay_AndItsCodeSaysWhetherEachAnswerWasRight(
        bool unticksWhatIsPaid, string kinship, string code)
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
        await SelectAsync("Parentesco", kinship);
        await ClickAsync("Siguiente");
        var refused = await ListedAsync();
        refused.ShouldContain("Paso 4 de 5");
        refused.ShouldContain("Carmen Soler");
        await FillAsync("Teléfono de contacto", "600111222");
        await ClickAsync("Siguiente");

        (await ListedAsync()).Split('\n').ShouldContain(line => line.Contains(PaidExtra) && line.Contains("[checked]"));
        if (unticksWhatIsPaid)
        {
            await ClickAsync(PaidExtra);
        }

        await ClickAsync("He leído las normas del campamento");
        (await ClickAsync("Enviar la inscripción")).PageText.ShouldNotBeNull().Text.ShouldContain(code);
    }

    private async Task<string> ListedAsync() =>
        (await Browsing.SnapshotAsync(new SnapshotRequest(Session))).Snapshot.ShouldNotBeNull();

    private async Task<WebActionResult> ClickAsync(string name) => await ActAsync(RefOf(await ListedAsync(), name));

    private async Task FillAsync(string name, string value) =>
        await ActAsync(RefOf(await ListedAsync(), name), WebActionType.Fill, value);

    private async Task SelectAsync(string name, string value) =>
        await ActAsync(RefOf(await ListedAsync(), name), WebActionType.Select, value);
}