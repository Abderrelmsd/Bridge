using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Bridge.GraphQl;
using Bridge.Rest;

namespace Bridge;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the connector runtime with the REST, GraphQL, gRPC, X-Road (X-tee), SFTP and Peppol protocols. Requires
    /// <c>AddWire</c>.
    /// </summary>
    public static IServiceCollection AddBridge(this IServiceCollection services)
    {
        services.TryAddSingleton<IConnectorStore, InMemoryConnectorStore>();
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.TryAddSingleton(sp => new AuthHeaderBuilder(sp.GetService<IConnectorSecretResolver>(), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<Peppol.ISmlResolver>(_ => new Peppol.DnsSmlResolver());
        services.AddSingleton<RestConnector>();
        services.AddSingleton<IConnectorProtocol>(sp => sp.GetRequiredService<RestConnector>());
        services.AddSingleton<IConnectorProtocol, GraphQlConnector>();
        services.AddSingleton<IConnectorProtocol, Grpc.GrpcConnector>();
        services.AddSingleton<IConnectorProtocol, XRoad.XRoadConnector>();
        services.AddSingleton<IConnectorProtocol>(sp => new Sftp.SftpConnector(sp.GetService<IConnectorSecretResolver>()));
        services.AddSingleton<IConnectorProtocol, Peppol.PeppolConnector>();
        services.TryAddSingleton<IConnectorRuntime, ConnectorRuntime>();
        return services;
    }

    /// <summary>Registers a secret resolver (e.g. one that calls Keep).</summary>
    public static IServiceCollection AddBridgeSecretResolver<T>(this IServiceCollection services) where T : class, IConnectorSecretResolver
        => services.AddSingleton<IConnectorSecretResolver, T>();
}
