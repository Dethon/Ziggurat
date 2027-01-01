using Microsoft.Extensions.AI;

namespace Domain.Tools;

// A tool as the session offers it, answering GetService<T>() with what was declared of it (its footprint, its reach),
// so whoever decides about a call asks the very function it is about to invoke. Everything the model sees is the
// inner function's.
internal sealed class DeclaringFunction<T>(AIFunction inner, T declaration) : DelegatingAIFunction(inner)
    where T : class
{
    public override object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(T)
            ? declaration
            : base.GetService(serviceType, serviceKey);
}