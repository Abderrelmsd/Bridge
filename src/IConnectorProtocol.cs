using System.Text.Json.Nodes;

namespace Bridge;

/// <summary>A protocol implementation (REST, GraphQL, gRPC). Implement to add more.</summary>
public interface IConnectorProtocol
{
    ConnectorProtocol Protocol { get; }

    /// <summary>Runs one operation. Remote application errors (HTTP 4xx, GraphQL errors, RPC status) come back as <c>Success=false</c>; transport failures (timeouts, open circuits) throw.</summary>
    Task<ConnectorResult> ExecuteAsync(ConnectorDefinition connector, ConnectorOperation operation, JsonObject arguments, CancellationToken cancellationToken = default);

    /// <summary>Discovers the remote schema: OpenAPI import (REST), introspection (GraphQL), reflection or uploaded .proto (gRPC).</summary>
    Task<ConnectorSchema> DiscoverAsync(ConnectorDefinition connector, SchemaSource? source = null, CancellationToken cancellationToken = default);
}

/// <summary>Entry point: routes to the protocol implementation named by the connector definition.</summary>
public interface IConnectorRuntime
{
    Task<ConnectorResult> ExecuteAsync(ConnectorDefinition connector, string operationName, JsonObject? arguments = null, CancellationToken cancellationToken = default);
    Task<ConnectorSchema> DiscoverAsync(ConnectorDefinition connector, SchemaSource? source = null, CancellationToken cancellationToken = default);
}

/// <summary>Resolves the secret behind <see cref="ConnectorAuth.SecretRef"/> at call time. Back it with Keep in products.</summary>
public interface IConnectorSecretResolver
{
    Task<string> ResolveAsync(string tenantId, string secretRef, CancellationToken cancellationToken = default);
}

/// <summary>Tenant-scoped persistence for connector definitions.</summary>
public interface IConnectorStore
{
    Task SaveAsync(ConnectorDefinition connector, CancellationToken ct = default);
    Task<ConnectorDefinition?> GetAsync(string tenantId, string id, CancellationToken ct = default);
    Task<IReadOnlyList<ConnectorDefinition>> ListAsync(string tenantId, CancellationToken ct = default);
    Task<bool> DeleteAsync(string tenantId, string id, CancellationToken ct = default);
}
