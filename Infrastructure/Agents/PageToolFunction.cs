using System.Text.Json;
using Domain.Agents;
using Domain.DTOs.Channel;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents;

// A tool a built app's ask offers and its page carries out, as the model has it: the page's own words, under a name
// of its own (PageTool.Callable), each call handed to the page. It declares no footprint, so no two calls of one
// message are carried out at once: a page's state is one, and only its code knows what each touches.
internal sealed class PageToolFunction(PageTool tool, PageToolCaller page) : AIFunction
{
    // What every page tool is measured as: an app names its own as it likes, and as many.
    public const string MeasuredAs = $"{PageTool.Prefix}*";

    public override string Name { get; } = PageTool.Callable(tool.Name);

    public override string Description => tool.Description;

    public override JsonElement JsonSchema => tool.Parameters;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
        await page(
            tool.Name,
            JsonSerializer.SerializeToElement<IDictionary<string, object?>>(
                new Dictionary<string, object?>(arguments), AIJsonUtilities.DefaultOptions),
            cancellationToken);
}