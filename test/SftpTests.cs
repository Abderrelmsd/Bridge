using System.Text.Json.Nodes;
using Bridge.Sftp;
using Microsoft.Extensions.DependencyInjection;

namespace Bridge.Tests;

public class SftpTests
{
    [Fact]
    public void Path_placeholders_come_from_arguments()
    {
        Assert.Equal("/outbox/INV-7.xml", SftpConnector.Fill("/outbox/{number}.xml", new JsonObject { ["number"] = "INV-7" }, "put"));
    }

    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData("a/b")]
    [InlineData("..")]
    public void A_path_argument_may_not_leave_its_folder(string value)
    {
        Assert.Throws<ConnectorException>(() => SftpConnector.Fill("/outbox/{name}", new JsonObject { ["name"] = value }, "put"));
    }

    [Fact]
    public async Task A_connector_without_a_host_key_is_refused_before_connecting()
    {
        using var sp = Host.Build(new Handler(), secrets: (_, _) => Task.FromResult("pw"));
        var c = new ConnectorDefinition("s1", "t1", "Bank", ConnectorProtocol.Sftp, "sftp://sftp.bank.test",
            [new ConnectorOperation("list", Sftp: new SftpBinding(SftpAction.List, "/in"))],
            new ConnectorAuth(ConnectorAuthType.Basic, "pw", Username: "example"));

        var ex = await Assert.ThrowsAsync<ConnectorException>(() => sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "list", new JsonObject()));
        Assert.Contains("SshHostKeySha256", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sign_in_needs_a_username_and_secret()
    {
        using var sp = Host.Build(new Handler(), secrets: (_, _) => Task.FromResult("pw"));
        var c = new ConnectorDefinition("s1", "t1", "Bank", ConnectorProtocol.Sftp, "sftp://sftp.bank.test",
            [new ConnectorOperation("list", Sftp: new SftpBinding(SftpAction.List, "/in"))],
            new ConnectorAuth(ConnectorAuthType.Bearer, "pw"), Settings: new ConnectorSettings(SshHostKeySha256: "abc"));

        await Assert.ThrowsAsync<ConnectorException>(() => sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "list", new JsonObject()));
    }
}
