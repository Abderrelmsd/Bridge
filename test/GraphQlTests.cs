using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Bridge.Tests;

public class GraphQlTests
{
    private const string Introspection = """
    { "data": { "__schema": {
      "queryType": { "name": "Query" }, "mutationType": { "name": "Mutation" },
      "types": [
        { "kind": "OBJECT", "name": "Query", "fields": [
          { "name": "user", "description": "Find a user", "args": [ { "name": "id", "type": { "kind": "NON_NULL", "name": null, "ofType": { "kind": "SCALAR", "name": "ID", "ofType": null } } } ],
            "type": { "kind": "OBJECT", "name": "User", "ofType": null } },
          { "name": "users", "args": [], "type": { "kind": "NON_NULL", "ofType": { "kind": "LIST", "ofType": { "kind": "NON_NULL", "ofType": { "kind": "OBJECT", "name": "User" } } } } }
        ] },
        { "kind": "OBJECT", "name": "Mutation", "fields": [
          { "name": "renameUser", "args": [
              { "name": "id", "type": { "kind": "NON_NULL", "ofType": { "kind": "SCALAR", "name": "ID" } } },
              { "name": "input", "type": { "kind": "NON_NULL", "ofType": { "kind": "INPUT_OBJECT", "name": "RenameInput" } } } ],
            "type": { "kind": "OBJECT", "name": "User" } }
        ] },
        { "kind": "OBJECT", "name": "User", "fields": [
          { "name": "id", "args": [], "type": { "kind": "NON_NULL", "ofType": { "kind": "SCALAR", "name": "ID" } } },
          { "name": "name", "args": [], "type": { "kind": "SCALAR", "name": "String" } },
          { "name": "role", "args": [], "type": { "kind": "ENUM", "name": "Role" } },
          { "name": "friends", "args": [], "type": { "kind": "LIST", "ofType": { "kind": "OBJECT", "name": "User" } } } ] },
        { "kind": "INPUT_OBJECT", "name": "RenameInput", "inputFields": [ { "name": "name", "type": { "kind": "NON_NULL", "ofType": { "kind": "SCALAR", "name": "String" } } } ] },
        { "kind": "ENUM", "name": "Role", "enumValues": [ { "name": "ADMIN" }, { "name": "USER" } ] },
        { "kind": "SCALAR", "name": "String" }, { "kind": "OBJECT", "name": "__Type", "fields": [] }
      ] } } }
    """;

    private readonly Handler _h = new();
    private static ConnectorDefinition Def(params ConnectorOperation[] ops) => new("g1", "t1", "GQL", ConnectorProtocol.GraphQl, "https://gql.test/graphql", ops);

    [Fact]
    public async Task Execute_sends_document_and_variables_and_returns_data()
    {
        _h.Respond = _ => Handler.Json(HttpStatusCode.OK, """{"data":{"user":{"name":"Ada"}}}""");
        using var sp = Host.Build(_h);
        var c = Def(new ConnectorOperation("user", GraphQl: new GraphQlBinding("query U($id: ID!) { user(id: $id) { name } }", "U")));

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "user", new JsonObject { ["id"] = "7" });

        Assert.True(r.Success);
        Assert.Equal("Ada", r.Data!["user"]!["name"]!.GetValue<string>());
        var body = JsonNode.Parse(_h.Seen.Single().Body!)!;
        Assert.Equal("7", body["variables"]!["id"]!.GetValue<string>());
        Assert.Equal("U", body["operationName"]!.GetValue<string>());
    }

    [Fact]
    public async Task Graphql_errors_become_a_failed_result()
    {
        _h.Respond = _ => Handler.Json(HttpStatusCode.OK, """{"data":null,"errors":[{"message":"boom"},{"message":"bang"}]}""");
        using var sp = Host.Build(_h);
        var c = Def(new ConnectorOperation("x", GraphQl: new GraphQlBinding("query { x }")));
        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "x");
        Assert.False(r.Success);
        Assert.Equal("boom; bang", r.Error);
    }

    [Fact]
    public async Task Introspection_import_builds_operations_types_and_documents()
    {
        using var sp = Host.Build(_h);
        var schema = await sp.GetRequiredService<IConnectorRuntime>().DiscoverAsync(Def(), new SchemaSource(Content: Introspection));

        Assert.Equal(["renameUser", "user", "users"], schema.Operations.Select(o => o.Name).Order());
        var user = schema.Operations.Single(o => o.Name == "user");
        Assert.Equal("User", user.Output);
        Assert.Equal(("id", "string", true), (user.Inputs[0].Name, user.Inputs[0].Type, user.Inputs[0].Required));
        Assert.Equal("query User($id: ID!) { user(id: $id) { id name } }", user.Binding.GraphQl!.Document);

        var rename = schema.Operations.Single(o => o.Name == "renameUser");
        Assert.True(rename.Mutating);
        Assert.StartsWith("mutation RenameUser($id: ID!, $input: RenameInput!) { renameUser(id: $id, input: $input)", rename.Binding.GraphQl!.Document);

        Assert.True(schema.Types["User"].Fields.Single(f => f.Name == "friends").Repeated);
        Assert.Equal(["ADMIN", "USER"], schema.Types["Role"].EnumValues);
        Assert.DoesNotContain("Query", schema.Types.Keys);
        Assert.DoesNotContain("__Type", schema.Types.Keys);
        Assert.Contains("users", schema.Operations.Select(o => o.Name));
    }

    [Fact]
    public async Task Discovery_without_content_runs_the_introspection_query()
    {
        _h.Respond = _ => Handler.Json(HttpStatusCode.OK, Introspection);
        using var sp = Host.Build(_h);
        var schema = await sp.GetRequiredService<IConnectorRuntime>().DiscoverAsync(Def());
        Assert.Equal(3, schema.Operations.Count);
        Assert.Contains("__schema", _h.Seen.Single().Body);
    }
}
