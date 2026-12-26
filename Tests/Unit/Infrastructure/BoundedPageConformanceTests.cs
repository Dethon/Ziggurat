using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// Playwright gives a question to a page no timeout, and forgetting the bound at one call held a tab until the ten
// minutes a call may work were up. Whoever works on a page is handed a BoundedPage, but the raw page is one property
// away, for what ends by itself (a navigation, a gesture on an element, an event), so nothing but this keeps a
// question from being put to it, or its mouse and keyboard from being used. Read from the compiled code, where a
// lambda, a method group and an alias all name the member they call. It covers the page, its frames, and locators
// and handles of its elements, in Infrastructure; McpServerApps' checks drive a browser of their own, on pages of
// their own.
public partial class BoundedPageConformanceTests
{
    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Type[] _asked =
        [typeof(IPage), typeof(IFrame), typeof(ILocator), typeof(IElementHandle), typeof(IJSHandle)];

    private static readonly Type[] _bounded = [typeof(BoundedPage), typeof(BoundedFrame), typeof(BoundedElement)];

    // Their Timeout is for finding the element, or ignored: what the script or the element then answers has none.
    private static readonly string[] _boundedOnlyWhileFinding =
    [
        nameof(ILocator.EvaluateAsync), nameof(ILocator.EvaluateHandleAsync), nameof(ILocator.BoundingBoxAsync),
        nameof(ILocator.IsVisibleAsync), nameof(ILocator.IsHiddenAsync)
    ];

    // What the page's own thread takes has no timeout either, so neither is held outside BoundedPage.
    private static readonly MethodInfo[] _takenByThePage =
    [
        typeof(IPage).GetProperty(nameof(IPage.Mouse))!.GetMethod!, typeof(IPage).GetProperty(nameof(IPage.Keyboard))!.GetMethod!
    ];

    // Answered by the browser and not by the page's own thread.
    private static readonly string[] _answeredByTheBrowser =
    [
        $"{nameof(IPage)}.{nameof(IPage.CloseAsync)}", $"{nameof(IPage)}.{nameof(IPage.RouteAsync)}"
    ];

    // A test's own script, which may wait as long as the test likes.
    private const string EscapeHatch = $"{nameof(PlaywrightWebBrowser)}.{nameof(PlaywrightWebBrowser.EvaluateOnSessionAsync)}";

    [Fact]
    public void NoQuestion_IsPutToARawPage() =>
        RawQuestions().Where(question => question.Asker != EscapeHatch).ShouldBeEmpty(
            "Playwright gives these no timeout, and a page whose script holds its thread never answers them. "
            + "Ask through the tab's BoundedPage, a BoundedFrame or a BoundedElement.");

    // Guards the scan above: one that recognised nothing would keep it green for ever.
    [Fact]
    public void TheEscapeHatch_IsFoundAskingARawPage() =>
        RawQuestions().ShouldContain((EscapeHatch, $"{nameof(IPage)}.{nameof(IPage.EvaluateAsync)}"));

    private static IReadOnlyList<(string Asker, string Question)> RawQuestions() =>
    [
        .. typeof(BoundedPage).Assembly.GetTypes()
            .Where(type => !_bounded.Contains(Outermost(type)))
            .SelectMany(type => type.GetMethods(Declared).Concat<MethodBase>(type.GetConstructors(Declared)))
            .SelectMany(method => Named(method).Where(IsAQuestion)
                .Select(question => (NameOf(method), $"{question.DeclaringType!.Name}.{question.Name}")))
            .Distinct()
            .Order()
    ];

    private static bool IsAQuestion(MethodBase named) =>
        named is MethodInfo method
        && _asked.Contains(method.DeclaringType)
        && (_takenByThePage.Contains(method)
            || (typeof(Task).IsAssignableFrom(method.ReturnType)
                && (_boundedOnlyWhileFinding.Contains(method.Name)
                    || !method.GetParameters().Any(parameter => parameter.ParameterType.GetProperty("Timeout") is not null))
                && !_answeredByTheBrowser.Contains($"{method.DeclaringType!.Name}.{method.Name}")));

    private static Type Outermost(Type type) => type.DeclaringType is { } around ? Outermost(around) : type;

    // The method as it is written: an async one's body, and a lambda's, are of a class the compiler named after it.
    private static string NameOf(MethodBase method)
    {
        var written = Written().Match($"{method.DeclaringType!.Name} {method.Name}");
        return $"{Outermost(method.DeclaringType).Name}.{(written.Success ? written.Groups[1].Value : method.Name)}";
    }

    [GeneratedRegex(@"<(\w+)>")]
    private static partial Regex Written();

    private static readonly IReadOnlyDictionary<short, OpCode> _opCodes =
        typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => (OpCode)field.GetValue(null)!)
            .ToDictionary(code => code.Value);

    // Every method a body calls or takes a delegate of.
    private static IEnumerable<MethodBase> Named(MethodBase method)
    {
        var body = method.GetMethodBody()?.GetILAsByteArray() ?? [];
        for (var at = 0; at < body.Length;)
        {
            var code = body[at] == 0xFE
                ? _opCodes[BinaryPrimitives.ReadInt16BigEndian(body.AsSpan(at))]
                : _opCodes[body[at]];
            at += code.Size;
            if (code.OperandType == OperandType.InlineMethod
                && method.Module.ResolveMethod(
                    BitConverter.ToInt32(body, at),
                    method.DeclaringType!.GetGenericArguments(),
                    method.IsGenericMethod ? method.GetGenericArguments() : null) is { } named)
            {
                yield return named;
            }

            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(body, at)),
                _ => 4
            };
        }
    }
}