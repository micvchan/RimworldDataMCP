using Microsoft.Extensions.DependencyInjection;
using RimworldDataServer.Services;

namespace RimworldDataServer;

/// <summary>
/// Bridges static MCP tool methods to DI-managed services.
/// Production uses the global provider; tests can override the provider thread-locally.
/// </summary>
public static class ServiceLocator
{
    private static IServiceProvider? _provider;
    private static readonly AsyncLocal<IServiceProvider?> _testProvider = new();

    public static void SetServiceProvider(IServiceProvider provider) => _provider = provider;

    public static void SetTestProvider(IServiceProvider? provider) => _testProvider.Value = provider;

    public static RimworldLocator Locator => GetRequiredService<RimworldLocator>();

    public static ModCatalogService Catalog => GetRequiredService<ModCatalogService>();

    public static DefCatalogService DefCatalog => GetRequiredService<DefCatalogService>();

    public static T GetRequiredService<T>() where T : notnull
    {
        var provider = _testProvider.Value ?? _provider
            ?? throw new InvalidOperationException("Service provider is not initialized.");
        return provider.GetRequiredService<T>();
    }
}
