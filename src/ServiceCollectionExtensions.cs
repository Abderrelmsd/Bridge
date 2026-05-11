using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Bridge.GraphQl;
using Bridge.Rest;

namespace Bridge;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers the connector runtime with REST, GraphQL and gRPC protocols. Requires <c>AddWire</c>.</summary>
    public static IServiceCollection AddBridge(this IServiceCollection services)
    {
        services.TryAddSingleton<IConnectorStore, InMemoryConnectorStore>();
        services.TryAddSingleton(sp => new AuthHeaderBuilder(sp.GetService<IConnectorSecretResolver>()));
        services.AddSingleton<IConnectorProtocol, RestConnector>();
        services.AddSingleton<IConnectorProtocol, GraphQlConnector>();
        services.AddSingleton<IConnectorProtocol, Grpc.GrpcConnector>();
        services.TryAddSingleton<IConnectorRuntime, ConnectorRuntime>();
        return services;
    }

    /// <summary>Registers a secret resolver (e.g. one that calls Keep).</summary>
    public static IServiceCollection AddBridgeSecretResolver<T>(this IServiceCollection services) where T : class, IConnectorSecretResolver
        => services.AddSingleton<IConnectorSecretResolver, T>();
}
