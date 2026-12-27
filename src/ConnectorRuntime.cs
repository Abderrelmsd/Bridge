using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Bridge;

internal sealed class ConnectorRuntime(IEnumerable<IConnectorProtocol> protocols) : IConnectorRuntime
{
    private readonly Dictionary<ConnectorProtocol, IConnectorProtocol> _protocols = protocols.ToDictionary(p => p.Protocol);

    public Task<ConnectorResult> ExecuteAsync(ConnectorDefinition connector, string operationName, JsonObject? arguments = null, CancellationToken ct = default)
    {
        var op = connector.Operations.FirstOrDefault(o => o.Name == operationName)
            ?? throw new ConnectorException($"Connector '{connector.Name}' has no operation '{operationName}'.");
        return For(connector).ExecuteAsync(connector, op, arguments ?? [], ct);
    }

    public Task<ConnectorSchema> DiscoverAsync(ConnectorDefinition connector, SchemaSource? source = null, CancellationToken ct = default)
        => For(connector).DiscoverAsync(connector, source, ct);

    private IConnectorProtocol For(ConnectorDefinition c)
        => _protocols.TryGetValue(c.Protocol, out var p) ? p : throw new ConnectorException($"No protocol implementation registered for {c.Protocol}.");
}

public sealed class InMemoryConnectorStore : IConnectorStore
{
    private readonly ConcurrentDictionary<(string Tenant, string Id), ConnectorDefinition> _items = new();

    public Task SaveAsync(ConnectorDefinition c, CancellationToken ct = default) { _items[(c.TenantId, c.Id)] = c; return Task.CompletedTask; }
    public Task<ConnectorDefinition?> GetAsync(string tenantId, string id, CancellationToken ct = default) => Task.FromResult(_items.GetValueOrDefault((tenantId, id)));
    public Task<IReadOnlyList<ConnectorDefinition>> ListAsync(string tenantId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ConnectorDefinition>>([.. _items.Where(kv => kv.Key.Tenant == tenantId).Select(kv => kv.Value).OrderBy(c => c.Name)]);
    public Task<bool> DeleteAsync(string tenantId, string id, CancellationToken ct = default) => Task.FromResult(_items.TryRemove((tenantId, id), out _));
}

/// <summary>Turns a <see cref="ConnectorAuth"/> into request headers, resolving the secret just-in-time.</summary>
internal sealed class AuthHeaderBuilder(IConnectorSecretResolver? secrets, TimeProvider time)
{
    public async Task<Dictionary<string, string>> BuildAsync(ConnectorDefinition c, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(c.Headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        var auth = c.Auth;
        if (auth is null or { Type: ConnectorAuthType.None }) return headers;

        if (string.IsNullOrEmpty(auth.SecretRef)) throw new ConnectorException($"Connector '{c.Name}' auth requires a SecretRef.");
        if (secrets is null) throw new ConnectorException("No IConnectorSecretResolver registered; cannot resolve connector credentials.");
        var secret = await secrets.ResolveAsync(c.TenantId, auth.SecretRef, ct).ConfigureAwait(false);

        switch (auth.Type)
        {
            case ConnectorAuthType.Bearer: headers["Authorization"] = $"Bearer {secret}"; break;
            case ConnectorAuthType.ApiKey: headers[auth.HeaderName ?? "X-Api-Key"] = secret; break;
            case ConnectorAuthType.Basic:
                headers["Authorization"] = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{auth.Username}:{secret}"));
                break;
            case ConnectorAuthType.SignedJwt:
                headers["Authorization"] = $"Bearer {Sign(auth.Jwt ?? throw new ConnectorException($"Connector '{c.Name}' needs its JWT settings."), secret, c.Name)}";
                break;
        }
        return headers;
    }

    private string Sign(SignedJwtSettings jwt, string pem, string connector)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var claims = new JsonObject { ["iss"] = jwt.Issuer, ["aud"] = jwt.Audience, ["iat"] = now, ["exp"] = now + jwt.LifetimeSeconds };
        if (jwt.Subject is not null) claims["sub"] = jwt.Subject;
        var content = $"{Part(new JsonObject { ["typ"] = "JWT", ["alg"] = "RS256", ["kid"] = jwt.KeyId })}.{Part(claims)}";
        using var rsa = RSA.Create();
        try { rsa.ImportFromPem(pem); }
        catch (Exception e) when (e is ArgumentException or CryptographicException) { throw new ConnectorException($"The signing key of connector '{connector}' is not an RSA private key (PEM)."); }
        return $"{content}.{Base64Url.EncodeToString(rsa.SignData(System.Text.Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";

        static string Part(JsonObject json) => Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()));
    }
}

public sealed class DelegateSecretResolver(Func<string, string, CancellationToken, Task<string>> resolve) : IConnectorSecretResolver
{
    public Task<string> ResolveAsync(string tenantId, string secretRef, CancellationToken ct = default) => resolve(tenantId, secretRef, ct);
}
