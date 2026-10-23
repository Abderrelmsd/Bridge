using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Bridge.Tests;

public class RestTests
{
    private readonly Handler _h = new();

    [Fact]
    public async Task Get_fills_path_and_sends_remaining_args_as_query_with_bearer_auth()
    {
        _h.Respond = _ => Handler.Json(HttpStatusCode.OK, """{"id":42,"name":"Ada"}""");
        using var sp = Host.Build(_h, secrets: (tenant, r) => Task.FromResult($"secret-for-{tenant}-{r}"));
        var c = Host.Rest(auth: new ConnectorAuth(ConnectorAuthType.Bearer, "tok"),
            ops: new ConnectorOperation("getUser", Rest: new RestBinding("GET", "/users/{id}")));

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "getUser", new JsonObject { ["id"] = 42, ["expand"] = "teams", ["tags"] = new JsonArray("a", "b c") });

        Assert.True(r.Success);
        Assert.Equal("Ada", r.Data!["name"]!.GetValue<string>());
        var seen = _h.Seen.Single();
        Assert.Equal("https://api.test/v1/users/42?expand=teams&tags=a&tags=b%20c", seen.Uri.AbsoluteUri);
        Assert.Equal("Bearer secret-for-t1-tok", seen.Headers["Authorization"]);
    }

    [Fact]
    public async Task Xml_responses_come_back_as_json()
    {
        // The ECB's daily reference rates, trimmed.
        _h.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                <?xml version="1.0" encoding="UTF-8"?>
                <gesmes:Envelope xmlns:gesmes="http://www.gesmes.org/xml/2002-08-01" xmlns="http://www.ecb.int/vocabulary/2002-08-01/eurofxref">
                  <gesmes:subject>Reference rates</gesmes:subject>
                  <Cube><Cube time="2026-10-23"><Cube currency="USD" rate="1.0812"/><Cube currency="SEK" rate="11.4335"/></Cube></Cube>
                </gesmes:Envelope>
                """, System.Text.Encoding.UTF8, "text/xml"),
        };
        using var sp = Host.Build(_h);
        var c = Host.Rest(ops: new ConnectorOperation("daily", Rest: new RestBinding("GET", "/eurofxref-daily.xml")));

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "daily", new JsonObject());

        Assert.True(r.Success);
        var day = r.Data!["Envelope"]!["Cube"]!["Cube"]!;
        Assert.Equal("2026-10-23", day["@time"]!.GetValue<string>());
        Assert.Equal([("USD", "1.0812"), ("SEK", "11.4335")], day["Cube"]!.AsArray().Select(x => (x!["@currency"]!.GetValue<string>(), x["@rate"]!.GetValue<string>())));
        Assert.Equal("Reference rates", r.Data["Envelope"]!["subject"]!.GetValue<string>());
        Assert.Contains("application/xml", _h.Seen.Single().Headers["Accept"]);
    }

    [Fact]
    public void Xml_with_a_dtd_is_refused() =>
        Assert.Throws<System.Xml.XmlException>(() => Bridge.Rest.XmlJson.Parse("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><x>&e;</x>"));

    [Fact]
    public async Task Post_sends_remaining_args_as_json_body_and_query_params_as_query()
    {
        using var sp = Host.Build(_h);
        var c = Host.Rest(ops: new ConnectorOperation("create", Rest: new RestBinding("POST", "/users", QueryParams: ["dryRun"])));
        await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "create", new JsonObject { ["name"] = "Ada", ["dryRun"] = true });

        var seen = _h.Seen.Single();
        Assert.Equal("https://api.test/v1/users?dryRun=true", seen.Uri.ToString());
        Assert.Equal("""{"name":"Ada"}""", seen.Body);
    }

    [Fact]
    public async Task Body_arg_becomes_the_whole_body()
    {
        using var sp = Host.Build(_h);
        var c = Host.Rest(ops: new ConnectorOperation("put", Rest: new RestBinding("PUT", "/items/{id}", BodyArg: "item")));
        await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "put", new JsonObject { ["id"] = "a/b", ["item"] = new JsonObject { ["x"] = 1 } });
        Assert.Equal("https://api.test/v1/items/a%2Fb", _h.Seen.Single().Uri.AbsoluteUri);
        Assert.Equal("""{"x":1}""", _h.Seen.Single().Body);
    }

    [Fact]
    public async Task Error_status_is_a_failed_result_not_an_exception()
    {
        _h.Respond = _ => Handler.Json(HttpStatusCode.NotFound, """{"error":"nope"}""");
        using var sp = Host.Build(_h);
        var c = Host.Rest(ops: new ConnectorOperation("g", Rest: new RestBinding("GET", "/x")));
        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "g");
        Assert.False(r.Success);
        Assert.Equal(404, r.StatusCode);
        Assert.Equal("nope", r.Data!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Missing_path_argument_and_unknown_operation_are_reported()
    {
        using var sp = Host.Build(_h);
        var c = Host.Rest(ops: new ConnectorOperation("g", Rest: new RestBinding("GET", "/x/{id}")));
        var rt = sp.GetRequiredService<IConnectorRuntime>();
        await Assert.ThrowsAsync<ConnectorException>(() => rt.ExecuteAsync(c, "g"));
        await Assert.ThrowsAsync<ConnectorException>(() => rt.ExecuteAsync(c, "nope"));
    }

    [Fact]
    public async Task Api_key_and_basic_auth()
    {
        using var sp = Host.Build(_h, secrets: (_, _) => Task.FromResult("pw"));
        var rt = sp.GetRequiredService<IConnectorRuntime>();
        var op = new ConnectorOperation("g", Rest: new RestBinding("GET", "/x"));
        await rt.ExecuteAsync(Host.Rest(auth: new ConnectorAuth(ConnectorAuthType.ApiKey, "k", "X-Key"), ops: op), "g");
        await rt.ExecuteAsync(Host.Rest(auth: new ConnectorAuth(ConnectorAuthType.Basic, "k", Username: "bob"), ops: op), "g");
        Assert.Equal("pw", _h.Seen[0].Headers["X-Key"]);
        Assert.Equal("Basic " + Convert.ToBase64String("bob:pw"u8.ToArray()), _h.Seen[1].Headers["Authorization"]);
    }

    [Fact]
    public async Task Auth_without_resolver_fails_clearly()
    {
        using var sp = Host.Build(_h);
        var c = Host.Rest(auth: new ConnectorAuth(ConnectorAuthType.Bearer, "k"), ops: new ConnectorOperation("g", Rest: new RestBinding("GET", "/x")));
        await Assert.ThrowsAsync<ConnectorException>(() => sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "g"));
    }

    private const string OpenApi = """
    {
      "openapi": "3.0.3",
      "paths": {
        "/pets": {
          "get": { "operationId": "listPets", "summary": "List pets",
            "parameters": [{ "name": "limit", "in": "query", "schema": { "type": "integer" } }],
            "responses": { "200": { "content": { "application/json": { "schema": { "type": "array", "items": { "$ref": "#/components/schemas/Pet" } } } } } } },
          "post": { "operationId": "createPet",
            "requestBody": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/NewPet" } } } },
            "responses": { "201": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Pet" } } } } } }
        },
        "/pets/{petId}": {
          "parameters": [{ "name": "petId", "in": "path", "required": true, "schema": { "type": "string" } }],
          "delete": { "responses": { "204": { "description": "gone" } } }
        }
      },
      "components": { "schemas": {
        "NewPet": { "type": "object", "required": ["name"], "properties": { "name": { "type": "string" }, "tag": { "type": "string" } } },
        "Pet": { "allOf": [ { "$ref": "#/components/schemas/NewPet" }, { "type": "object", "properties": { "id": { "type": "integer", "format": "int64" }, "photo": { "type": "string", "format": "byte" } } } ] }
      } }
    }
    """;

    [Fact]
    public async Task OpenApi_import_produces_operations_types_and_runnable_bindings()
    {
        using var sp = Host.Build(_h);
        var rt = sp.GetRequiredService<IConnectorRuntime>();
        var schema = await rt.DiscoverAsync(Host.Rest(), new SchemaSource(Content: OpenApi));

        Assert.Equal(["createPet", "delete_pets_petId", "listPets"], schema.Operations.Select(o => o.Name).Order());
        var list = schema.Operations.Single(o => o.Name == "listPets");
        Assert.Equal("Pet", list.Output);
        Assert.False(list.Mutating);
        Assert.Equal(("limit", "integer"), (list.Inputs.Single().Name, list.Inputs.Single().Type));

        var create = schema.Operations.Single(o => o.Name == "createPet");
        Assert.True(create.Mutating);
        Assert.Equal(["name", "tag"], create.Inputs.Select(i => i.Name));
        Assert.True(create.Inputs[0].Required);

        var del = schema.Operations.Single(o => o.Name == "delete_pets_petId");
        Assert.True(del.Inputs.Single().Required);

        var pet = schema.Types["Pet"];
        Assert.Equal(["name", "tag", "id", "photo"], pet.Fields.Select(f => f.Name)); // allOf merged
        Assert.Equal("bytes", pet.Fields.Single(f => f.Name == "photo").Type);

        // the imported bindings execute
        var connector = Host.Rest(ops: []) with { Operations = schema.ToOperations() };
        await rt.ExecuteAsync(connector, "listPets", new JsonObject { ["limit"] = 5 });
        Assert.EndsWith("/pets?limit=5", _h.Seen.Single().Uri.ToString());
    }

    [Fact]
    public async Task OpenApi_can_be_fetched_from_a_url_and_invalid_documents_are_rejected()
    {
        _h.Respond = _ => Handler.Json(HttpStatusCode.OK, OpenApi);
        using var sp = Host.Build(_h);
        var rt = sp.GetRequiredService<IConnectorRuntime>();
        var schema = await rt.DiscoverAsync(Host.Rest(), new SchemaSource(Url: new Uri("https://api.test/openapi.json")));
        Assert.Equal(3, schema.Operations.Count);

        await Assert.ThrowsAsync<ConnectorException>(() => rt.DiscoverAsync(Host.Rest(), new SchemaSource(Content: "openapi: 3.0.0\npaths: {}")));
        await Assert.ThrowsAsync<ConnectorException>(() => rt.DiscoverAsync(Host.Rest(), new SchemaSource(Content: """{"hello":1}""")));
        await Assert.ThrowsAsync<ConnectorException>(() => rt.DiscoverAsync(Host.Rest()));
    }

    [Fact]
    public async Task Store_is_tenant_scoped()
    {
        using var sp = Host.Build(_h);
        var store = sp.GetRequiredService<IConnectorStore>();
        await store.SaveAsync(Host.Rest());
        await store.SaveAsync(Host.Rest() with { TenantId = "t2" });
        Assert.Single(await store.ListAsync("t1"));
        Assert.Null(await store.GetAsync("t3", "c1"));
        Assert.True(await store.DeleteAsync("t1", "c1"));
        Assert.Empty(await store.ListAsync("t1"));
        Assert.Single(await store.ListAsync("t2"));
    }
}
