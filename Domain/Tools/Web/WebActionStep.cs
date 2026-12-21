using Domain.Contracts;

namespace Domain.Tools.Web;

// One action of several sent in one call, as the model writes it.
public record WebActionStep(
    string? Ref = null,
    WebActionType Action = WebActionType.Click,
    string? Value = null,
    string? EndRef = null);