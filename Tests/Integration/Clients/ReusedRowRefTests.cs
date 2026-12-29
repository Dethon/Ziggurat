using System.Text.RegularExpressions;
using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A list drawn by index keeps its row elements and writes the next item into them. After a delete the button
// that was B's is C's: the ref still named the element, and a second click deleted what nobody had named.
[Collection(PlaywrightCollections.IsolatedSessionsH)]
public class ReusedRowRefTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableFact]
    public Task ARef_NamesItsOwnItem_HoweverItsRowIsDrawn() => SideBySide.RunAsync(
        (IReadOnlyList<Func<string, Task>>[])
        [
            [
                ARowReusedForAnotherItem_TakesANewNumber_AndTheOldOneDeletesNothing,
                ARowThePageReusedOnItsOwn_RefusesTheRefItHad, RowsThatNowHoldItemsNeverSeen_RefuseTheRefsTheyHad,
                ALinkThatNowNamesTheNextItem_TakesANewNumber
            ],
            [
                ARowThatStaysItsItems_KeepsItsRefs, ARefWhoseElementIsGone_IsAnsweredWithWhatThePageDrewSince,
                AControlDrawnAnewUnderTheSameWords_IsToldWithItsNewNumber
            ]
        ],
        cases => HermeticPage.WithOwnPageAsync(fixture, "", async (sessionId, _) =>
        {
            foreach (var drawn in cases)
            {
                await drawn(sessionId);
            }
        }),
        cases => string.Join(", ", cases.Select(drawn => drawn.Method.Name)));

    // Rows of one control each, drawn by index; `press` is what the control does to its item.
    private static string DrawnByIndex(string row, string press) =>
        $$"""
          () => {
              window.items = ['Alice', 'Bruno', 'Carla'];
              window.said = [];
              const main = document.getElementById('main');
              window.draw = () => {
                  while (main.children.length > items.length) main.lastChild.remove();
                  items.forEach((item, index) => {
                      if (!main.children[index]) {
                          const row = document.createElement('div');
                          row.innerHTML = `{{row}}`;
                          row.querySelector('.act').onclick = () => { said.push(items[index]); {{press}}; draw(); };
                          main.append(row);
                      }
                      main.children[index].querySelector('.name').textContent = items[index];
                  });
              };
              draw();
              return document.body.offsetHeight;
          }
          """;

    private const string DeleteRow = """<span class="name"></span> <button class="act">Delete</button>""";
    private const string LinkRow = """<a href="#" class="act name"></a>""";
    private const string DeleteItem = "items.splice(index, 1)";

    private static IReadOnlyList<string> RefsOf(string? snapshot, string line) =>
        [.. Regex.Matches(snapshot ?? "", $@"{line} \[ref=(e-\d+)\]").Select(match => match.Groups[1].Value)];

    private async Task WithRowsAsync(string sessionId, string script, Func<string, Task> act)
    {
        await HermeticPage.InjectAsync(fixture.Browser, sessionId, "<div id=\"main\"></div><button>Save</button>");
        await fixture.Browser.EvaluateOnSessionAsync<int>(sessionId, script);
        await act(await SnapshotAsync(sessionId));
    }

    private async Task<string> SnapshotAsync(string sessionId) =>
        (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();

    private Task<WebActionResult> ClickAsync(string sessionId, string @ref) =>
        fixture.Browser.ActionAsync(new WebActionRequest(sessionId, @ref));

    private Task<string> SaidAsync(string sessionId) =>
        fixture.Browser.EvaluateOnSessionAsync<string>(sessionId, "() => said.join(',')");

    private Task ARowReusedForAnotherItem_TakesANewNumber_AndTheOldOneDeletesNothing(string sessionId) =>
        WithRowsAsync(sessionId, DrawnByIndex(DeleteRow, DeleteItem), async snapshot =>
        {
            var deletes = RefsOf(snapshot, "button \"Delete\"");
            deletes.Count.ShouldBe(3, snapshot);

            var first = await ClickAsync(sessionId, deletes[0]);
            first.Status.ShouldBe(WebActionStatus.Success, first.ErrorMessage);

            // The rows left are told under the numbers they have now, though each reads as a line did before.
            var fresh = RefsOf(first.Snapshot, "button \"Delete\"").Except(deletes).ToList();
            fresh.Count.ShouldBe(2, first.Snapshot);

            var second = await ClickAsync(sessionId, deletes[1]);
            second.Status.ShouldBe(WebActionStatus.ElementNotFound, second.Snapshot);
            (await SaidAsync(sessionId)).ShouldBe("Alice");

            var meant = await ClickAsync(sessionId, fresh[0]);
            meant.Status.ShouldBe(WebActionStatus.Success, meant.ErrorMessage);
            (await SaidAsync(sessionId)).ShouldBe("Alice,Bruno");
        });

    private Task ARowThePageReusedOnItsOwn_RefusesTheRefItHad(string sessionId) =>
        WithRowsAsync(sessionId, DrawnByIndex(DeleteRow, DeleteItem), async snapshot =>
        {
            var deletes = RefsOf(snapshot, "button \"Delete\"");
            await fixture.Browser.EvaluateOnSessionAsync<int>(
                sessionId, "() => { items.shift(); draw(); return document.body.offsetHeight; }");

            var refused = await ClickAsync(sessionId, deletes[0]);
            refused.Status.ShouldBe(WebActionStatus.ElementNotFound, refused.Snapshot);
            refused.ErrorMessage.ShouldNotBeNull().ShouldContain("another item");
            (await SaidAsync(sessionId)).ShouldBe("");

            // The refusal carries the refs the rows have now, and nothing of what the page kept.
            var fresh = RefsOf(refused.Snapshot, "button \"Delete\"");
            fresh.Count.ShouldBe(2, refused.Snapshot);
            refused.Snapshot.ShouldNotBeNull().ShouldNotContain("Save");
            (await ClickAsync(sessionId, fresh[1])).Status.ShouldBe(WebActionStatus.Success);
            (await SaidAsync(sessionId)).ShouldBe("Carla");
        });

    // A long list draws only the rows on screen, and a scroll writes items never seen into them.
    private Task RowsThatNowHoldItemsNeverSeen_RefuseTheRefsTheyHad(string sessionId) =>
        WithRowsAsync(sessionId, DrawnByIndex(DeleteRow, DeleteItem), async snapshot =>
        {
            await fixture.Browser.EvaluateOnSessionAsync<int>(
                sessionId, "() => { items = ['Diego', 'Elena', 'Felix']; draw(); return document.body.offsetHeight; }");

            var refused = await ClickAsync(sessionId, RefsOf(snapshot, "button \"Delete\"")[1]);
            refused.Status.ShouldBe(WebActionStatus.ElementNotFound, refused.Snapshot);
            (await SaidAsync(sessionId)).ShouldBe("");
        });

    // The control's own words are the item's: no lookalikes, and the diff listed only the name that went.
    private Task ALinkThatNowNamesTheNextItem_TakesANewNumber(string sessionId) =>
        WithRowsAsync(sessionId, DrawnByIndex(LinkRow, DeleteItem), async snapshot =>
        {
            var bruno = RefOf(snapshot, "Bruno");
            var first = await ClickAsync(sessionId, RefOf(snapshot, "Alice"));

            RefOf(first.Snapshot, "Bruno").ShouldNotBe(bruno);
            (await ClickAsync(sessionId, bruno)).Status.ShouldBe(WebActionStatus.ElementNotFound);
            (await SaidAsync(sessionId)).ShouldBe("Alice");
        });

    // What changes inside a row that stays its item's leaves its refs alone: words beside the control, the
    // control's own words, and two controls that trade theirs.
    private Task ARowThatStaysItsItems_KeepsItsRefs(string sessionId) =>
        WithRowsAsync(
            sessionId,
            """
            () => {
                document.getElementById('main').innerHTML = `
                    <div>Alice <i>waiting 1s</i> <button class="d">Delete</button></div>
                    <div>Bruno <i>waiting 1s</i> <button class="d">Delete</button></div>
                    <div>First song <button class="p">Play</button></div>
                    <div>Second song <button class="p">Pause</button></div>
                    <section><h2>January</h2><button class="n">Next</button></section>
                    <section><h2>Rooms</h2><button class="n">Next</button></section>`;
                window.said = [];
                const [one, two] = document.querySelectorAll('.p');
                one.onclick = two.onclick = () => {
                    [one.textContent, two.textContent] = [two.textContent, one.textContent];
                    document.querySelectorAll('i').forEach((i, n) => i.textContent = n ? 'done' : 'running 2s');
                    document.querySelector('h2').textContent = 'February';
                };
                return document.body.offsetHeight;
            }
            """,
            async snapshot =>
            {
                var before = RefsOf(snapshot, "button \"[A-Za-z]+\"");
                before.Count.ShouldBe(7, snapshot);

                var clicked = await ClickAsync(sessionId, RefOf(snapshot, "Play"));
                clicked.Status.ShouldBe(WebActionStatus.Success, clicked.ErrorMessage);

                RefsOf(await SnapshotAsync(sessionId), "button \"[A-Za-z]+\"").ShouldBe(before);
            });

    // Drawn anew by the page itself, between two calls: the old ref names nothing, and the answer says what does.
    private Task ARefWhoseElementIsGone_IsAnsweredWithWhatThePageDrewSince(string sessionId) =>
        WithRowsAsync(
            sessionId,
            """
            () => {
                document.getElementById('main').innerHTML = '<form><button type="button">Check</button></form>';
                return document.body.offsetHeight;
            }
            """,
            async snapshot =>
            {
                await fixture.Browser.EvaluateOnSessionAsync<int>(sessionId,
                    "() => { document.querySelector('form').innerHTML = '<button type=button>Check again</button>'; return document.body.offsetHeight; }");

                var refused = await ClickAsync(sessionId, RefOf(snapshot, "Check"));
                refused.Status.ShouldBe(WebActionStatus.ElementNotFound);
                refused.Snapshot.ShouldNotBeNull().ShouldStartWith("- form");
                refused.Snapshot.ShouldNotContain("Save");
                (await ClickAsync(sessionId, RefOf(refused.Snapshot, "Check again"))).Status.ShouldBe(WebActionStatus.Success);

                // With nothing drawn in its place there is nothing to list, and it says that.
                await fixture.Browser.EvaluateOnSessionAsync<int>(sessionId,
                    "() => { document.querySelector('form').remove(); return document.body.offsetHeight; }");
                var bare = await ClickAsync(sessionId, RefOf(refused.Snapshot, "Check again"));
                bare.Snapshot.ShouldBeNull();
                bare.Hint.ShouldNotBeNull().ShouldContain("nothing new");
            });

    // A form drawn anew by its framework reads as it did, and every ref on it is gone.
    private Task AControlDrawnAnewUnderTheSameWords_IsToldWithItsNewNumber(string sessionId) =>
        WithRowsAsync(
            sessionId,
            """
            () => {
                window.said = [];
                const main = document.getElementById('main');
                window.draw = () => {
                    main.innerHTML = '<button class="a">Check</button><label>City <input></label>';
                    main.querySelector('.a').onclick = draw;
                };
                draw();
                return document.body.offsetHeight;
            }
            """,
            async snapshot =>
            {
                var clicked = await ClickAsync(sessionId, RefOf(snapshot, "Check"));

                RefOf(clicked.Snapshot, "City").ShouldNotBe(RefOf(snapshot, "City"));
                clicked.Snapshot.ShouldNotBeNull().ShouldNotContain("\"Save\"");
            });
}