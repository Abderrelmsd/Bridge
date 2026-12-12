using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Bridge.Sftp;

/// <summary>
/// SFTP (SSH.NET). The endpoint is <c>sftp://host[:port]</c>. Signing in: <see cref="ConnectorAuthType.Basic"/> (username and a
/// password secret) or <see cref="ConnectorAuthType.SshKey"/> (username and a private-key secret). The server's host key must
/// match <see cref="ConnectorSettings.SshHostKeySha256"/>; there is no "trust on first use". A missing file or a refused
/// permission comes back as <c>Success = false</c>; an unreachable server or rejected credentials throw.
/// </summary>
internal sealed partial class SftpConnector(IConnectorSecretResolver? secrets) : IConnectorProtocol
{
    public ConnectorProtocol Protocol => ConnectorProtocol.Sftp;

    public async Task<ConnectorResult> ExecuteAsync(ConnectorDefinition c, ConnectorOperation op, JsonObject args, CancellationToken ct = default)
    {
        var binding = op.Sftp ?? throw new ConnectorException($"Operation '{op.Name}' has no SFTP binding.");
        var path = Fill(binding.Path, args, op.Name);
        using var client = new SftpClient(await ConnectionAsync(c, ct).ConfigureAwait(false));
        var expected = c.Settings?.SshHostKeySha256?.TrimEnd('=')
            ?? throw new ConnectorException($"Connector '{c.Name}' needs Settings.SshHostKeySha256 (the server's host key fingerprint).");
        client.HostKeyReceived += (_, e) => e.CanTrust = string.Equals(e.FingerPrintSHA256.TrimEnd('='), expected, StringComparison.Ordinal);

        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
            switch (binding.Action)
            {
                case SftpAction.Upload:
                    var content = args[binding.ContentArg] is JsonValue value && value.TryGetValue<string>(out var text)
                        ? text
                        : throw new ConnectorException($"Missing argument '{binding.ContentArg}' for operation '{op.Name}'.");
                    var payload = binding.Base64 ? Convert.FromBase64String(content) : Encoding.UTF8.GetBytes(content);
                    await using (var upload = new MemoryStream(payload))
                    {
                        await client.UploadFileAsync(upload, path, ct).ConfigureAwait(false);
                    }

                    return new ConnectorResult(true, null, new JsonObject { ["path"] = path, ["bytes"] = payload.Length });

                case SftpAction.Download:
                    await using (var download = new MemoryStream())
                    {
                        await client.DownloadFileAsync(path, download, ct).ConfigureAwait(false);
                        var bytes = download.ToArray();
                        return new ConnectorResult(true, null, new JsonObject
                        {
                            ["path"] = path,
                            [binding.ContentArg] = binding.Base64 ? Convert.ToBase64String(bytes) : Encoding.UTF8.GetString(bytes),
                        });
                    }

                case SftpAction.List:
                    var files = new JsonArray();
                    await foreach (var file in client.ListDirectoryAsync(path, ct).ConfigureAwait(false))
                    {
                        if (file.Name is "." or "..")
                        {
                            continue;
                        }

                        files.Add(new JsonObject
                        {
                            ["name"] = file.Name,
                            ["path"] = file.FullName,
                            ["size"] = file.Length,
                            ["modified"] = file.LastWriteTimeUtc,
                            ["directory"] = file.IsDirectory,
                        });
                    }

                    return new ConnectorResult(true, null, files);

                case SftpAction.Delete:
                    await client.DeleteFileAsync(path, ct).ConfigureAwait(false);
                    return new ConnectorResult(true, null, new JsonObject { ["path"] = path });

                case SftpAction.Move:
                    var target = Fill(binding.TargetPath ?? throw new ConnectorException($"Operation '{op.Name}' moves a file: set TargetPath."), args, op.Name);
                    await client.RenameFileAsync(path, target, ct).ConfigureAwait(false);
                    return new ConnectorResult(true, null, new JsonObject { ["path"] = target });

                default:
                    throw new ConnectorException($"Unknown SFTP action {binding.Action}.");
            }
        }
        catch (SftpPathNotFoundException ex)
        {
            return new ConnectorResult(false, null, null, $"Not found: {ex.Message}");
        }
        catch (SftpPermissionDeniedException ex)
        {
            return new ConnectorResult(false, null, null, $"Permission denied: {ex.Message}");
        }
        catch (Exception ex) when (ex is SshException or SocketException or IOException && ex is not ConnectorException)
        {
            throw new ConnectorException($"SFTP server of connector '{c.Name}' could not be used: {ex.Message}", ex);
        }
    }

    public Task<ConnectorSchema> DiscoverAsync(ConnectorDefinition c, SchemaSource? source = null, CancellationToken ct = default) =>
        throw new ConnectorException("SFTP has no schema to discover; define the operations (upload, download, list, delete, move) directly.");

    private async Task<ConnectionInfo> ConnectionAsync(ConnectorDefinition c, CancellationToken ct)
    {
        var uri = new Uri(c.Endpoint);
        if (!string.Equals(uri.Scheme, "sftp", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConnectorException($"Connector '{c.Name}': an SFTP endpoint looks like sftp://host:22.");
        }

        var auth = c.Auth;
        if (auth is not { Type: ConnectorAuthType.Basic or ConnectorAuthType.SshKey, Username: { Length: > 0 } user, SecretRef: { Length: > 0 } secretRef })
        {
            throw new ConnectorException($"Connector '{c.Name}' signs in with Basic (password) or SshKey auth, with a username and a SecretRef.");
        }

        if (secrets is null)
        {
            throw new ConnectorException("No IConnectorSecretResolver registered; cannot resolve connector credentials.");
        }

        var secret = await secrets.ResolveAsync(c.TenantId, secretRef, ct).ConfigureAwait(false);
        AuthenticationMethod method = auth.Type == ConnectorAuthType.SshKey
            ? new PrivateKeyAuthenticationMethod(user, new PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(secret))))
            : new PasswordAuthenticationMethod(user, secret);
        return new ConnectionInfo(uri.Host, uri.IsDefaultPort || uri.Port < 0 ? 22 : uri.Port, user, method);
    }

    /// <summary>Fills <c>{placeholders}</c> from the arguments; a value may not climb out of its folder.</summary>
    internal static string Fill(string template, JsonObject args, string operation) => PlaceholderRegex().Replace(template, match =>
    {
        var name = match.Groups[1].Value;
        if (args[name] is not JsonValue value || !value.TryGetValue<string>(out var text) || text.Length == 0)
        {
            text = args[name]?.ToJsonString() ?? throw new ConnectorException($"Missing path argument '{name}' for operation '{operation}'.");
        }

        if (text.Contains('/') || text.Contains('\\') || text is "." or "..")
        {
            throw new ConnectorException($"Path argument '{name}' for operation '{operation}' may not contain a folder.");
        }

        return text;
    });

    [GeneratedRegex(@"\{([^}/]+)\}")]
    private static partial Regex PlaceholderRegex();
}
