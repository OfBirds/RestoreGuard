using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace RestoreGuard.Cli;

/// <summary>
/// Reads the hand-editable files (config, reporting, suppressions) strictly, and prints
/// their JSON Schema. Both come from the same record types, so they cannot disagree. A
/// setting nobody reads is an error: silently ignoring a misspelled section means its
/// check never runs and the audit stays green.
/// </summary>
internal static class ConfigJson
{
    /// <summary>What <c>restoreguard schema &lt;name&gt;</c> can print.</summary>
    public static readonly IReadOnlyDictionary<string, (Type Type, string Description)> Schemas =
        new Dictionary<string, (Type, string)>(StringComparer.Ordinal)
        {
            ["config"] = (typeof(RestoreGuardConfig),
                "RestoreGuard's config, restoreguard.json. Every section is optional: a check runs only when its "
                + "section is present. Comments and trailing commas are allowed. Unknown settings are rejected."),
            ["reporting"] = (typeof(ReportingConfig),
                "The file reportingFile points at (reporting.json): where each audit delivers its JSON report. "
                + "Every destination is optional, and the report goes to all of them."),
            ["suppressions"] = (typeof(List<Core.Suppression>),
                "The file suppressionsFile points at (suppressions.json): findings the owner decided to accept. "
                + "They stay visible in every report."),
        };

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    /// <summary>Disallow is what makes the schema say additionalProperties: false.</summary>
    private static readonly JsonSerializerOptions SchemaOptions = new(Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>Reads one file. Returns null and adds every problem to
    /// <paramref name="errors"/> when anything in it is wrong. Values are never echoed:
    /// these files can hold secrets.</summary>
    /// <param name="root">How messages name the file's top level ("" for the main config).</param>
    public static T? Read<T>(string path, string root, List<string> errors) where T : class
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                CommentHandling = Options.ReadCommentHandling,
                AllowTrailingCommas = Options.AllowTrailingCommas,
            });
            var before = errors.Count;
            Check(doc.RootElement, typeof(T), root, errors);
            return errors.Count > before ? null : doc.RootElement.Deserialize<T>(Options);
        }
        catch (JsonException ex)
        {
            errors.Add($"{path} is not valid JSON (line {ex.LineNumber + 1}): {WithoutPosition(ex.Message)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{path} cannot be read: {ex.Message}");
        }
        return null;
    }

    /// <summary>Walks the document against the type it will become, so one run reports
    /// every problem at once, each with its path.</summary>
    private static void Check(JsonElement value, Type type, string path, List<string> errors)
    {
        var info = Options.GetTypeInfo(type);
        var name = path.Length == 0 ? "the file" : path;
        switch (info.Kind)
        {
            case JsonTypeInfoKind.Object when value.ValueKind == JsonValueKind.Object:
                CheckObject(value, info, path, errors);
                break;

            case JsonTypeInfoKind.Enumerable when value.ValueKind == JsonValueKind.Array:
                foreach (var (item, i) in value.EnumerateArray().Select((item, i) => (item, i)))
                {
                    if (item.ValueKind == JsonValueKind.Null)
                        errors.Add($"{path}[{i}] is null.");
                    else
                        Check(item, info.ElementType!, $"{path}[{i}]", errors);
                }
                break;

            case JsonTypeInfoKind.Object:
                errors.Add($"{name} must be an object {{ … }}.");
                break;

            case JsonTypeInfoKind.Enumerable:
                errors.Add($"{name} must be a list [ … ].");
                break;

            default:
                try
                {
                    value.Deserialize(type, Options);
                }
                catch (JsonException)
                {
                    errors.Add($"{name} must be {Describe(type)}.");
                }
                break;
        }
    }

    private static void CheckObject(JsonElement value, JsonTypeInfo info, string path, List<string> errors)
    {
        // Computed, [JsonIgnore]d members are listed too, with no accessors.
        var known = info.Properties.Where(p => p.Set is not null).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string At(string setting) => path.Length == 0 ? setting : $"{path}.{setting}";

        foreach (var member in value.EnumerateObject())
        {
            if (member.Name == "$schema")
                continue; // editors read it to offer completion
            var property = known.FirstOrDefault(p => p.Name.Equals(member.Name, StringComparison.OrdinalIgnoreCase));
            if (property is null)
            {
                var names = known.Select(p => p.Name).ToList();
                errors.Add($"{At(member.Name)} is not a known setting "
                    + (Closest(member.Name, names) is { } hint ? $"(did you mean {hint}?)." : $"(known here: {string.Join(", ", names)})."));
            }
            else if (!seen.Add(member.Name))
            {
                errors.Add($"{At(property.Name)} appears twice, and only the last one would be used.");
            }
            else if (member.Value.ValueKind == JsonValueKind.Null)
            {
                if (property.AssociatedParameter is { IsNullable: false })
                    errors.Add($"{At(property.Name)} is null.");
            }
            else
            {
                Check(member.Value, property.PropertyType, At(property.Name), errors);
            }
        }

        foreach (var missing in known.Where(p => p.AssociatedParameter is { HasDefaultValue: false } && !seen.Contains(p.Name)))
            errors.Add($"{At(missing.Name)} is missing.");
    }

    /// <summary>The JSON Schema of one of the files, described by the
    /// <see cref="DescriptionAttribute"/>s on its record's parameters.</summary>
    public static string Schema(string name)
    {
        var (type, description) = Schemas[name];
        var schema = SchemaOptions.GetJsonSchemaAsNode(type, new JsonSchemaExporterOptions
        {
            TransformSchemaNode = (context, node) =>
            {
                // The exporter cannot see the nullability of list items or of the root, and
                // calls both nullable. Check rejects null in either place.
                if (context.Path is [] or [.., "items"] && node is JsonObject item && item["type"] is JsonArray types)
                    item["type"] = types[0]!.DeepClone();

                if (context.PropertyInfo?.AssociatedParameter?.AttributeProvider is { } parameter && node is JsonObject property)
                {
                    if (parameter.GetCustomAttributes(typeof(DescriptionAttribute), false) is [DescriptionAttribute text])
                        property.Insert(0, "description", text.Description);
                    if (parameter.GetCustomAttributes(typeof(AllowedValuesAttribute), false) is [AllowedValuesAttribute allowed])
                        property["enum"] = new JsonArray([.. allowed.Values.Select(v => JsonValue.Create((string?)v))]);
                    if (property.TryGetPropertyValue("default", out var value) && value is null)
                        property.Remove("default"); // "optional" already says it
                }
                return node;
            },
        }).AsObject();

        schema.Insert(0, "$schema", "https://json-schema.org/draft/2020-12/schema");
        schema.Insert(1, "title", $"RestoreGuard {name}");
        schema.Insert(2, "description", description);
        if (schema["properties"] is JsonObject properties)
            properties.Insert(0, "$schema", new JsonObject { ["type"] = "string" });
        return schema.ToJsonString(InteractiveMode.WizardJson);
    }

    private static string Describe(Type type) => (Nullable.GetUnderlyingType(type) ?? type) switch
    {
        var t when t == typeof(string) => "a string",
        var t when t == typeof(bool) => "true or false",
        var t when t == typeof(int) => "a whole number",
        var t when t == typeof(DateOnly) => "a date (\"yyyy-MM-dd\")",
        _ => "a number",
    };

    /// <summary>The framework appends a zero-based "LineNumber: 4 | BytePositionInLine: 2."</summary>
    private static string WithoutPosition(string message) =>
        message.IndexOf(" LineNumber:", StringComparison.Ordinal) is var cut and >= 0 ? message[..cut] : message;

    /// <summary>The known name a typo was probably meant to be: a shortened or extended
    /// form ("kubernetes"), or a letter or two off ("pveNoeds").</summary>
    private static string? Closest(string name, IReadOnlyList<string> known) =>
        known.FirstOrDefault(k => name.Length >= 4
            && (k.StartsWith(name, StringComparison.OrdinalIgnoreCase) || name.StartsWith(k, StringComparison.OrdinalIgnoreCase)))
        ?? known.Where(k => Distance(name, k) <= Math.Min(2, k.Length / 3)).MinBy(k => Distance(name, k));

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var substitution = diagonal + (char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1);
                diagonal = row[j];
                row[j] = Math.Min(substitution, Math.Min(row[j], row[j - 1]) + 1);
            }
        }
        return row[b.Length];
    }
}
