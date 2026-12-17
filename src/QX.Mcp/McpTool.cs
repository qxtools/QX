using System.Collections.ObjectModel;
using System.Text.Json;

namespace Qx.Mcp;

public sealed class McpTool
{
    private object? _input_schema;
    private Func<object>? _input_schema_factory;
    private object? _output_schema;
    private Func<object?>? _output_schema_factory;
    private bool _output_schema_loaded;

    public required string Name { get; init; }
    public string? Title { get; init; }
    public required string Description { get; init; }

    public object InputSchema
    {
        get => _input_schema ??= _input_schema_factory?.Invoke()
            ?? throw new InvalidOperationException($"Tool '{Name}' has no input schema.");
        init => _input_schema = value;
    }

    public Func<object>? InputSchemaFactory
    {
        init => _input_schema_factory = value;
    }

    public object? OutputSchema
    {
        get
        {
            if (!_output_schema_loaded && _output_schema_factory is { } factory)
            {
                _output_schema = factory();
                _output_schema_loaded = true;
            }
            return _output_schema;
        }
        init
        {
            _output_schema = value;
            _output_schema_loaded = true;
        }
    }

    public Func<object?>? OutputSchemaFactory
    {
        init => _output_schema_factory = value;
    }

    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }
    public required McpToolAnnotations Annotations { get; init; }
    public required Func<JsonElement, CancellationToken, Task<string>> Handler { get; init; }

    /// <summary>Capabilities the configuration must grant before this tool may run.</summary>
    public McpCapability Capability { get; init; } = McpCapability.None;
    public McpRuntimeCapability RuntimeCapability { get; init; } = McpRuntimeCapability.None;

    /// <summary>
    /// Whether tools/list offers the tool when the configuration names no filter of its own. An
    /// unlisted tool stays reachable through list_mcp_tools, read_mcp_tool and call_mcp_tool.
    /// </summary>
    public bool Listed { get; init; } = true;

    /// <summary>
    /// Resolves the per-request deadline in milliseconds from the call arguments.
    /// A tool without a selector, or one returning zero, runs without a deadline.
    /// </summary>
    public Func<JsonElement, int>? Timeout { get; init; }
}

/// <summary>Privileges a tool needs, gated by the persisted <see cref="McpConfig"/> flags.</summary>
[Flags]
public enum McpCapability
{
    None = 0,

    /// <summary>Compiles and runs arbitrary C# inside the QX process.</summary>
    Execute = 1,

    /// <summary>Creates, overwrites, renames or deletes files in the script library.</summary>
    FileWrite = 2,

    /// <summary>Reads or mutates the editor tabs.</summary>
    Editor = 4
}

[Flags]
public enum McpRuntimeCapability
{
    None = 0,
    Editor = 1
}

public sealed record McpToolAnnotations(
    bool ReadOnlyHint,
    bool DestructiveHint,
    bool IdempotentHint,
    bool OpenWorldHint);

public sealed class McpToolException : Exception
{
    public McpToolException(
        string message,
        IReadOnlyDictionary<string, object?>? metadata = null) : base(message)
    {
        Metadata = metadata is null
            ? new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>())
            : new ReadOnlyDictionary<string, object?>(
                new Dictionary<string, object?>(metadata, StringComparer.Ordinal));
    }

    public IReadOnlyDictionary<string, object?> Metadata { get; }
}
