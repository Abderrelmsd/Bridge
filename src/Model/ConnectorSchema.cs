namespace Bridge;

/// <summary>
/// Protocol-neutral description of what a connector can do. <c>Type</c> is a primitive (<c>string, integer, number, boolean, bytes, object</c>)
/// or the name of an entry in <see cref="ConnectorSchema.Types"/>. Weave diffs these; Ferry maps against them.
/// </summary>
public sealed record FieldSchema(string Name, string Type, bool Required = false, bool Repeated = false, string? Description = null, int? Number = null, string? NativeType = null);

public sealed record TypeSchema(string Name, IReadOnlyList<FieldSchema> Fields, IReadOnlyList<string>? EnumValues = null, IReadOnlyDictionary<string, int>? EnumNumbers = null, bool IsMapEntry = false);

/// <param name="Output">Type name of the successful response body, if known.</param>
/// <param name="Binding">A ready-to-run operation, so a discovered schema can become a connector definition directly.</param>
public sealed record OperationSchema(string Name, string? Description, IReadOnlyList<FieldSchema> Inputs, string? Output, ConnectorOperation Binding, bool Mutating = false);

public sealed record ConnectorSchema(ConnectorProtocol Protocol, IReadOnlyList<OperationSchema> Operations, IReadOnlyDictionary<string, TypeSchema> Types)
{
    public IReadOnlyList<ConnectorOperation> ToOperations() => [.. Operations.Select(o => o.Binding)];
}

/// <summary>Where discovery reads from: inline <see cref="Content"/> (uploaded spec / .proto), or a <see cref="Url"/> to fetch. Neither = protocol default (introspection, reflection).</summary>
public sealed record SchemaSource(string? Content = null, Uri? Url = null);
