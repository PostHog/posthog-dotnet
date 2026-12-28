using System.Text.Json;
using System.Text.Json.Serialization;

namespace PostHog.Api;

/// <summary>
/// Reads one flag record of a <c>/flags</c> response.
/// </summary>
/// <remarks>
/// <para>
/// A <c>/flags?v=4</c> record carries one typed <c>value</c> (boolean, string, number, object or null). A record
/// without a <c>value</c> member comes from a server that does not support <c>v=4</c> and answered with the older
/// record: its value is <c>variant</c>, or <c>enabled</c> when there is no variant, and its config version is 1.
/// </para>
/// <para>
/// Unknown fields are ignored. A known field with the wrong JSON type makes only that record unreadable, which then
/// reads as a disabled flag. The other flags in the response are unaffected.
/// </para>
/// </remarks>
internal sealed class FeatureFlagResultJsonConverter : JsonConverter<FeatureFlagResult>
{
    /// <summary>The largest magnitude up to which a double names exactly one integer (2^53).</summary>
    const double MaxExactInteger = 9007199254740992;

    /// <summary>A null record is unreadable rather than a missing <see cref="FeatureFlagResult"/>.</summary>
    public override bool HandleNull => true;

    public override FeatureFlagResult Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var record = JsonElement.ParseValue(ref reader);

        // A record that is not an object says nothing about which records the server sends.
        var hasTypedValue = true;
        try
        {
            if (record.ValueKind != JsonValueKind.Object)
            {
                throw new UnreadableFieldException("record");
            }
            hasTypedValue = record.TryGetProperty("value", out var value);
            return hasTypedValue ? ReadTypedRecord(record, value) : ReadOlderRecord(record);
        }
        catch (UnreadableFieldException e)
        {
            return Unreadable(e.Field, hasTypedValue);
        }
        catch (InvalidOperationException)
        {
            // Text that is valid JSON but not valid Unicode, such as a lone surrogate escape.
            return Unreadable("record", hasTypedValue);
        }
    }

    public override void Write(Utf8JsonWriter writer, FeatureFlagResult value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Flag records are only read.");

    static FeatureFlagResult Unreadable(string field, bool hasTypedValue) => new()
    {
        HasTypedValue = hasTypedValue,
        UnreadableField = field,
        Metadata = new FeatureFlagMetadata()
    };

    static FeatureFlagResult ReadTypedRecord(JsonElement record, JsonElement value)
    {
        var metadata = ReadObject(record, "metadata", "metadata");
        var result = ReadSharedFields(record, metadata) with { HasTypedValue = true };
        if (metadata is { } context)
        {
            result = result with
            {
                Metadata = result.Metadata with
                {
                    ConfigVersion = ReadInt32(context, "config_version", "metadata.config_version"),
                    RuleType = ReadString(context, "rule_type", "metadata.rule_type"),
                    RuleId = ReadString(context, "rule_id", "metadata.rule_id"),
                    VariantKey = ReadString(context, "variant_key", "metadata.variant_key"),
                    ForcedVariant = ReadBoolean(context, "forced_variant", "metadata.forced_variant")
                }
            };
            // Checked like every known field, but not kept: nothing in the SDK uses it.
            ReadInteger(context, "experiment_id", "metadata.experiment_id");
        }

        var rendered = RenderValue(result, value);

        // A failed record has no value and no payload, whatever it carries.
        return result.Failed == true
            ? result with { Metadata = result.Metadata with { Payload = null } }
            : rendered;
    }

    static FeatureFlagResult ReadOlderRecord(JsonElement record)
    {
        // Rule context is not part of this record, so any it carries is ignored.
        var result = ReadSharedFields(record, ReadObject(record, "metadata", "metadata"));
        var enabled = ReadBoolean(record, "enabled", "enabled") ?? false;
        var variant = ReadString(record, "variant", "variant");
        return result with
        {
            Enabled = enabled,
            Variant = variant,
            Value = result.Failed == true ? null : variant ?? (object)enabled,
            Metadata = result.Metadata with { ConfigVersion = 1 }
        };
    }

    static FeatureFlagResult ReadSharedFields(JsonElement record, JsonElement? metadata)
    {
        var reason = ReadObject(record, "reason", "reason");
        return new FeatureFlagResult
        {
            // The map key is the flag key, so this one is only checked and then replaced.
            Key = ReadString(record, "key", "key")!,
            Failed = ReadBoolean(record, "failed", "failed"),
            Reason = reason is { } reasonFields
                ? new EvaluationReason
                {
                    Code = ReadString(reasonFields, "code", "reason.code"),
                    Description = ReadString(reasonFields, "description", "reason.description"),
                    ConditionIndex = ReadInt32(reasonFields, "condition_index", "reason.condition_index")
                }
                : null!,
            Metadata = metadata is { } metadataFields
                ? new FeatureFlagMetadata
                {
                    Id = ReadInt32(metadataFields, "id", "metadata.id"),
                    Version = ReadInt32(metadataFields, "version", "metadata.version"),
                    Payload = ReadPayload(metadataFields),
                    Description = ReadString(metadataFields, "description", "metadata.description"),
                    HasExperiment = ReadBoolean(metadataFields, "has_experiment", "metadata.has_experiment")
                }
                : new FeatureFlagMetadata()
        };
    }

    /// <summary>
    /// Renders a typed value the way older records carry it, which the public API returns: a string is the variant,
    /// null is disabled, and a number or object is enabled with the value as the payload.
    /// </summary>
    static FeatureFlagResult RenderValue(FeatureFlagResult result, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => result with { Enabled = false },
        JsonValueKind.True => result with { Enabled = true, Value = true },
        JsonValueKind.False => result with { Enabled = false, Value = false },
        JsonValueKind.String => RenderString(result, value.GetString()!),
        JsonValueKind.Number or JsonValueKind.Object => result with
        {
            Enabled = true,
            // Cloned so that the value does not keep the rest of the record in memory.
            Value = value.Clone(),
            // The value is its own payload, so a payload sent next to it is ignored.
            Metadata = result.Metadata with { Payload = value.GetRawText() }
        },
        _ => throw new UnreadableFieldException("value")
    };

    static FeatureFlagResult RenderString(FeatureFlagResult result, string value) =>
        result with { Enabled = true, Variant = value, Value = value };

    /// <summary>A payload is JSON encoded in a string. One that is sent decoded is kept as its JSON text.</summary>
    static string? ReadPayload(JsonElement metadata) =>
        Find(metadata, "payload") is { } payload
            ? payload.ValueKind == JsonValueKind.String ? payload.GetString() : payload.GetRawText()
            : null;

    static JsonElement? ReadObject(JsonElement parent, string name, string field) =>
        Find(parent, name) is not { } element ? null
        : element.ValueKind == JsonValueKind.Object ? element
        : throw new UnreadableFieldException(field);

    static string? ReadString(JsonElement parent, string name, string field) =>
        Find(parent, name) is not { } element ? null
        : element.ValueKind == JsonValueKind.String ? element.GetString()
        : throw new UnreadableFieldException(field);

    static bool? ReadBoolean(JsonElement parent, string name, string field) =>
        Find(parent, name) is not { } element ? null
        : element.ValueKind is JsonValueKind.True or JsonValueKind.False ? element.GetBoolean()
        : throw new UnreadableFieldException(field);

    static int? ReadInt32(JsonElement parent, string name, string field) =>
        ReadInteger(parent, name, field) switch
        {
            null => null,
            >= int.MinValue and <= int.MaxValue and var integer => (int)integer,
            _ => throw new UnreadableFieldException(field)
        };

    /// <summary>Reads an integral number. JSON has one number type, so <c>2.0</c> is an integer.</summary>
    static long? ReadInteger(JsonElement parent, string name, string field)
    {
        if (Find(parent, name) is not { } element)
        {
            return null;
        }
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetInt64(out var integer))
            {
                return integer;
            }
            if (element.TryGetDouble(out var number)
                && Math.Abs(number) <= MaxExactInteger
                && Math.Floor(number).Equals(number))
            {
                return (long)number;
            }
        }
        throw new UnreadableFieldException(field);
    }

    /// <summary>Finds a member. One that is null reads as absent.</summary>
    static JsonElement? Find(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var element) && element.ValueKind != JsonValueKind.Null
            ? element
            : null;

#pragma warning disable CA1032, CA1064 // Never leaves this converter.
    sealed class UnreadableFieldException(string field) : Exception
#pragma warning restore CA1032, CA1064
    {
        public string Field { get; } = field;
    }
}
