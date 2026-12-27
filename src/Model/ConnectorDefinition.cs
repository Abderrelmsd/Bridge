namespace Bridge;

public enum ConnectorProtocol { Rest, GraphQl, Grpc, XRoad, Sftp, Peppol }

/// <summary>
/// How a connector signs in. <see cref="SshKey"/> is for SFTP: the secret is a private key (OpenSSH or PEM).
/// <see cref="SignedJwt"/>: the secret is an RSA private key (PEM), and every call carries a short-lived token signed with it (RS256).
/// </summary>
public enum ConnectorAuthType { None, ApiKey, Bearer, Basic, SshKey, SignedJwt }

/// <summary>What the token of <see cref="ConnectorAuthType.SignedJwt"/> says: the key's id (<c>kid</c>), <c>iss</c>, <c>aud</c>, <c>sub</c> when the service wants one, and how long it is valid.</summary>
public sealed record SignedJwtSettings(string KeyId, string Issuer, string Audience, string? Subject = null, int LifetimeSeconds = 600);

/// <summary>How to authenticate. Secret values are never stored here — <see cref="SecretRef"/> is resolved at call time via <see cref="IConnectorSecretResolver"/> (e.g. from Keep).</summary>
public sealed record ConnectorAuth(ConnectorAuthType Type, string? SecretRef = null, string? HeaderName = null, string? Username = null, SignedJwtSettings? Jwt = null);

/// <summary>REST binding. <c>{name}</c> placeholders in <see cref="Path"/> are filled from arguments; see <see cref="RestConnector"/> for body/query rules.</summary>
/// <remarks>
/// <paramref name="FileArg"/> sends that argument as a file upload (multipart/form-data, the part named after the argument): an object
/// with <c>fileName</c>, <c>contentType</c> and <c>content</c> (base64); the remaining arguments become form fields.
/// </remarks>
public sealed record RestBinding(string Method, string Path, IReadOnlyList<string>? QueryParams = null, string? BodyArg = null, string? FileArg = null);

/// <summary>GraphQL binding: arguments become the document's variables.</summary>
public sealed record GraphQlBinding(string Document, string? OperationName = null);

/// <summary>gRPC unary binding. Requires the definition's <see cref="ConnectorDefinition.Schema"/> to describe the message types.</summary>
public sealed record GrpcBinding(string Service, string Method, string? RequestType = null, string? ResponseType = null);

/// <summary>An X-Road (X-tee) member or subsystem: the client a connector calls as.</summary>
public sealed record XRoadMemberId(string Instance, string MemberClass, string MemberCode, string? Subsystem = null)
{
    public override string ToString() => Subsystem is null ? $"{Instance}/{MemberClass}/{MemberCode}" : $"{Instance}/{MemberClass}/{MemberCode}/{Subsystem}";
}

/// <summary>An X-Road service: the provider's subsystem and the service code (and version, for SOAP services that have one).</summary>
public sealed record XRoadServiceId(string Instance, string MemberClass, string MemberCode, string Subsystem, string ServiceCode, string? ServiceVersion = null)
{
    public override string ToString() => $"{Instance}/{MemberClass}/{MemberCode}/{Subsystem}/{ServiceCode}";
}

/// <summary>X-Road's two message protocols.</summary>
public enum XRoadMessageStyle { Soap, Rest }

/// <summary>
/// X-Road binding. SOAP: the arguments become the request element (<see cref="RequestElement"/>, by default the service code, in
/// <see cref="RequestNamespace"/>); a string argument named <see cref="BodyArg"/> that holds XML goes in as XML. REST:
/// <see cref="Method"/>, <see cref="Path"/> and <see cref="FileArg"/> (a file upload) follow the REST binding's rules, under the service's <c>/r1/...</c> address.
/// </summary>
public sealed record XRoadBinding(
    XRoadServiceId Service,
    XRoadMessageStyle Style = XRoadMessageStyle.Soap,
    string? RequestNamespace = null,
    string? RequestElement = null,
    string? BodyArg = null,
    string Method = "POST",
    string? Path = null,
    string? FileArg = null);

/// <summary>What an SFTP operation does.</summary>
public enum SftpAction { Upload, Download, List, Delete, Move }

/// <summary>
/// SFTP binding. <c>{placeholders}</c> in <see cref="Path"/> and <see cref="TargetPath"/> (Move) come from arguments. Upload sends
/// the <see cref="ContentArg"/> argument (text, or base64 when <see cref="Base64"/>); Download returns the file the same way.
/// </summary>
public sealed record SftpBinding(SftpAction Action, string Path, string? TargetPath = null, string ContentArg = "content", bool Base64 = false);

/// <summary>What a Peppol operation does.</summary>
public enum PeppolAction
{
    /// <summary>Finds a participant's SMP through the SML and reads which documents it receives, and where.</summary>
    Lookup,

    /// <summary>Wraps a business document in its Standard Business Document Header and hands it to the access point.</summary>
    Send,
}

/// <summary>Peppol binding. Send needs the document type and process identifiers, unless the arguments carry them.</summary>
public sealed record PeppolBinding(PeppolAction Action, string? DocumentTypeId = null, string? ProcessId = null);

public sealed record ConnectorOperation(
    string Name,
    string? Description = null,
    RestBinding? Rest = null,
    GraphQlBinding? GraphQl = null,
    GrpcBinding? Grpc = null,
    XRoadBinding? XRoad = null,
    SftpBinding? Sftp = null,
    PeppolBinding? Peppol = null);

/// <summary>
/// Peppol settings. <see cref="AccessPoint"/> is the connector of the access point that carries the messages (an access-point
/// provider's API, as REST); <see cref="AccessPointOperation"/> receives the arguments <c>document</c> (the SBDH, as XML),
/// <c>sender</c>, <c>receiver</c>, <c>documentTypeId</c>, <c>processId</c> and <c>instanceId</c>.
/// </summary>
public sealed record PeppolSettings(
    string SenderId,
    string SenderCountry,
    ConnectorDefinition? AccessPoint = null,
    string AccessPointOperation = "send",
    string SmlZone = PeppolSettings.ProductionSml)
{
    /// <summary>Peppol's production SML zone.</summary>
    public const string ProductionSml = "edelivery.tech.ec.europa.eu";

    /// <summary>Peppol's test SML zone.</summary>
    public const string TestSml = "acc.edelivery.tech.ec.europa.eu";
}

/// <summary>
/// Settings for protocols that need more than an endpoint: the X-Road client the connector calls as, the SFTP server's host
/// key (SHA-256 fingerprint, base64 as OpenSSH prints it; connections to any other key are refused), and Peppol's.
/// </summary>
public sealed record ConnectorSettings(XRoadMemberId? XRoadClient = null, string? SshHostKeySha256 = null, PeppolSettings? Peppol = null);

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
    ConnectorSchema? Schema = null,
    ConnectorSettings? Settings = null);

public sealed record ConnectorResult(bool Success, int? StatusCode, System.Text.Json.Nodes.JsonNode? Data, string? Error = null, IReadOnlyDictionary<string, string>? Headers = null);

public class ConnectorException(string message, Exception? inner = null) : Exception(message, inner);
