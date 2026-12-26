namespace KrakenSaten.GitHubTray;

/// <summary>
/// Runtime read-only enforcement: any HTTP request whose method is not GET is
/// rejected before it reaches the network. The self-test asserts this guard is
/// functional; a code review confirms every call site issues GET.
/// </summary>
internal sealed class ReadOnlyGuardHandler : DelegatingHandler
{
    public ReadOnlyGuardHandler(HttpMessageHandler inner) : base(inner)
    {
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!HttpMethod.Get.Equals(request.Method))
        {
            throw new InvalidOperationException(
                $"GitHub Tray is read-only: only GET requests are allowed (attempted {request.Method}).");
        }

        return base.SendAsync(request, cancellationToken);
    }
}