using ScreenAgent.Core.Services;

namespace ScreenAgent.App;

public sealed class DelegateConfirmationProvider : IConfirmationProvider
{
    public Func<ConfirmationRequest, CancellationToken, Task<bool>> Handler { get; set; } = (_, _) => Task.FromResult(false);
    public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken ct = default) => Handler(request, ct);
}
