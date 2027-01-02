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
    /// Optional isolated data root directory (<c>--data-dir &lt;path&gt;</c>) redirecting settings,
    /// SQLite history, style profile, audio archives, and single-instance mutex scoping.
    /// </summary>
    public string? DataDirectory { get; init; }

    /// <summary>
    /// Optional E2E audio hook (<c>--e2e-synthetic-audio</c>) replacing only <see cref="VoiceMore.Core.Models.IAudioRecorder"/>
    /// with a deterministic 16 kHz formant speech generator while keeping every other service production.
    /// </summary>
    public bool UseSyntheticAudio { get; init; }

    /// <summary>
    /// Optional DI override hook allowing <c>--ui-walkthrough</c> or automated tests
    /// to replace platform services with deterministic mocks before the service provider is built.
    /// </summary>
    public Action<IServiceCollection>? ConfigureServiceOverrides { get; init; }
}
