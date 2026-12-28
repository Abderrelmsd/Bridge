using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Bridge.Tests;

public class SignedJwtTests
{
    private static readonly ConnectorOperation Get = new("get", Rest: new RestBinding("GET", "/x"));
    private readonly Handler _h = new();

    [Fact]
    public async Task Every_call_carries_a_fresh_token_the_public_key_verifies()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        using var sp = Host.Build(_h, secrets: (_, _) => Task.FromResult(pem));
        var c = Host.Rest(auth: new ConnectorAuth(ConnectorAuthType.SignedJwt, "key", Jwt: new SignedJwtSettings("app-1", "issuer", "api.test", LifetimeSeconds: 300)), ops: Get);

        await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "get");

        var token = _h.Seen.Single().Headers["Authorization"]["Bearer ".Length..].Split('.');
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes($"{token[0]}.{token[1]}"), Base64Url.DecodeFromChars(token[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var header = JsonNode.Parse(Base64Url.DecodeFromChars(token[0]))!;
        Assert.Equal(("JWT", "RS256", "app-1"), ((string?)header["typ"], (string?)header["alg"], (string?)header["kid"]));
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(token[1]))!;
        Assert.Equal(("issuer", "api.test"), ((string?)claims["iss"], (string?)claims["aud"]));
        Assert.Equal(300, (long)claims["exp"]! - (long)claims["iat"]!);
        Assert.InRange((long)claims["iat"]!, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.Null(claims["sub"]);
    }

    [Fact]
    public async Task A_wrong_key_or_missing_settings_say_so_without_showing_the_key()
    {
        using var sp = Host.Build(_h, secrets: (_, _) => Task.FromResult("not-a-key"));
        var runtime = sp.GetRequiredService<IConnectorRuntime>();

        var wrong = await Assert.ThrowsAsync<ConnectorException>(() => runtime.ExecuteAsync(
            Host.Rest(auth: new ConnectorAuth(ConnectorAuthType.SignedJwt, "key", Jwt: new SignedJwtSettings("a", "i", "a")), ops: Get), "get"));
        Assert.DoesNotContain("not-a-key", wrong.ToString());
        await Assert.ThrowsAsync<ConnectorException>(() => runtime.ExecuteAsync(Host.Rest(auth: new ConnectorAuth(ConnectorAuthType.SignedJwt, "key"), ops: Get), "get"));
        Assert.Empty(_h.Seen);
    }
}
