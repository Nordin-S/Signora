using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

[assembly: AssemblyFixture(typeof(Signora.Api.Tests.Auth.MockIdp))]

namespace Signora.Api.Tests.Auth;

/// <summary>
/// mock-oauth2-server, the dev IdP (docker-compose.dev.yml), one container per test assembly. Its
/// interactive login form takes a subject and the ID token's extra claims as JSON.
/// </summary>
public sealed class MockIdp : IAsyncLifetime
{
    /// <summary>Keep in step with docker-compose.dev.yml.</summary>
    private const string Image = "ghcr.io/navikt/mock-oauth2-server:6.1.5@sha256:d88e445d55c4ff6eed59b02d86adfece47d985233b1616fb712669b98328c8a2";

    private readonly IContainer _container = new ContainerBuilder(Image)
        .WithPortBinding(8080, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/isalive")))
        .Build();

    /// <summary>The issuer is derived from the request's host, so the API and the tests use this one.</summary>
    public string Issuer => $"http://{_container.Hostname}:{_container.GetMappedPublicPort(8080)}/default";

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
