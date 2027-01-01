using Microsoft.Extensions.DependencyInjection;

namespace VoiceMore.App.Services;

/// <summary>
/// Parsed command-line launch options passed from <see cref="Program"/> into <see cref="App"/>.
/// </summary>
public sealed record AppLaunchOptions
{
    public bool StartInBackground { get; init; }
    public bool IsUiWalkthrough { get; init; }
    public string? WalkthroughOutputDirectory { get; init; }
    public string? WalkthroughScenario { get; init; }

    /// <summary>
    /// Optional DI override hook allowing <c>--ui-walkthrough</c> or automated tests
    /// to replace platform services with deterministic mocks before the service provider is built.
    /// </summary>
    public Action<IServiceCollection>? ConfigureServiceOverrides { get; init; }
}
