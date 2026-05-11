namespace Bridge;

public enum ConnectorProtocol { Rest, GraphQl, Grpc }

public enum ConnectorAuthType { None, ApiKey, Bearer, Basic }

/// <summary>How to authenticate. Secret values are never stored here — <see cref="SecretRef"/> is resolved at call time via <see cref="IConnectorSecretResolver"/> (e.g. from Keep).</summary>
public sealed record ConnectorAuth(ConnectorAuthType Type, string? SecretRef = null, string? HeaderName = null, string? Username = null);

/// <summary>REST binding. <c>{name}</c> placeholders in <see cref="Path"/> are filled from arguments; see <see cref="RestConnector"/> for body/query rules.</summary>
public sealed record RestBinding(string Method, string Path, IReadOnlyList<string>? QueryParams = null, string? BodyArg = null);

/// <summary>GraphQL binding: arguments become the document's variables.</summary>
public sealed record GraphQlBinding(string Document, string? OperationName = null);

/// <summary>gRPC unary binding. Requires the definition's <see cref="ConnectorDefinition.Schema"/> to describe the message types.</summary>
public sealed record GrpcBinding(string Service, string Method, string? RequestType = null, string? ResponseType = null);

public sealed record ConnectorOperation(string Name, string? Description = null, RestBinding? Rest = null, GraphQlBinding? GraphQl = null, GrpcBinding? Grpc = null);

/// <summary>A customer-defined connection to an external system.</summary>
public sealed record ConnectorDefinition(
    string Id,
    string TenantId,
    string Name,
    ConnectorProtocol Protocol,
    string Endpoint,
    IReadOnlyList<ConnectorOperation> Operations,
    ConnectorAuth? Auth = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? PolicyName = null,
    ConnectorSchema? Schema = null);

public sealed record ConnectorResult(bool Success, int? StatusCode, System.Text.Json.Nodes.JsonNode? Data, string? Error = null, IReadOnlyDictionary<string, string>? Headers = null);

public class ConnectorException(string message, Exception? inner = null) : Exception(message, inner);
