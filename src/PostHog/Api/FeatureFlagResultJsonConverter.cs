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
        using var document = JsonDocument.ParseValue(ref reader);
        var element = document.RootElement;

        // A record that is not an object says nothing about which records the server sends.
        var hasTypedValue = true;
        try
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new UnreadableFieldException("record");
            }
            hasTypedValue = element.TryGetProperty("value", out var value);
            var record = new Fields(element);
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

    static FeatureFlagResult ReadTypedRecord(Fields record, JsonElement value)
    {
        var metadata = record.Object("metadata");
        var result = ReadSharedFields(record, metadata) with { HasTypedValue = true };
        if (metadata is { } context)
        {
            result = result with
            {
                Metadata = result.Metadata with
                {
                    ConfigVersion = context.Int32("config_version"),
                    RuleType = context.String("rule_type"),
                    RuleId = context.String("rule_id"),
                    VariantKey = context.String("variant_key"),
                    ForcedVariant = context.Boolean("forced_variant")
                }
            };
            // Checked like every known field, but not kept: nothing in the SDK uses it.
            context.Integer("experiment_id");
        }

        var rendered = RenderValue(result, value);

        // A failed record has no value and no payload, whatever it carries.
        return result.Failed == true
            ? result with { Metadata = result.Metadata with { Payload = null } }
            : rendered;
    }

    static FeatureFlagResult ReadOlderRecord(Fields record)
    {
        // Rule context is not part of this record, so any it carries is ignored.
        var result = ReadSharedFields(record, record.Object("metadata"));
        var enabled = record.Boolean("enabled") ?? false;
        var variant = record.String("variant");
        return result with
        {
            Enabled = enabled,
            Variant = variant,
            Value = result.Failed == true ? null : variant ?? (object)enabled,
            Metadata = result.Metadata with { ConfigVersion = 1 }
        };
    }

    static FeatureFlagResult ReadSharedFields(Fields record, Fields? metadata)
    {
        var reason = record.Object("reason");
        return new FeatureFlagResult
        {
            // Checked like every known field. The key of the flag itself is the map key.
            Key = record.String("key")!,
            Failed = record.Boolean("failed"),
            Reason = reason is { } reasonFields
                ? new EvaluationReason
                {
                    Code = reasonFields.String("code"),
                    Description = reasonFields.String("description"),
                    ConditionIndex = reasonFields.Int32("condition_index")
                }
                : null!,
            Metadata = metadata is { } metadataFields
                ? new FeatureFlagMetadata
                {
                    Id = metadataFields.Int32("id"),
                    Version = metadataFields.Int32("version"),
                    Payload = metadataFields.Payload(),
                    Description = metadataFields.String("description"),
                    HasExperiment = metadataFields.Boolean("has_experiment")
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
            // Cloned because the document is disposed once the record is read.
            Value = value.Clone(),
            // The value is its own payload, so a payload sent next to it is ignored.
            Metadata = result.Metadata with { Payload = value.GetRawText() }
        },
        _ => throw new UnreadableFieldException("value")
    };

    static FeatureFlagResult RenderString(FeatureFlagResult result, string value) =>
        result with { Enabled = true, Variant = value, Value = value };

    /// <summary>
    /// The known fields of one object in the record. Reading one with the wrong JSON type throws an
    /// <see cref="UnreadableFieldException"/> that names it by its path.
    /// </summary>
    readonly record struct Fields(JsonElement Element, string Path = "")
    {
        public Fields? Object(string name) =>
            Find(name) is not { } element ? null
            : element.ValueKind == JsonValueKind.Object ? new Fields(element, $"{Path}{name}.")
            : throw Unreadable(name);

        public string? String(string name) =>
            Find(name) is not { } element ? null
            : element.ValueKind == JsonValueKind.String ? element.GetString()
            : throw Unreadable(name);

        public bool? Boolean(string name) =>
            Find(name) is not { } element ? null
            : element.ValueKind is JsonValueKind.True or JsonValueKind.False ? element.GetBoolean()
            : throw Unreadable(name);

        public int? Int32(string name) =>
            Integer(name) switch
            {
                null => null,
                >= int.MinValue and <= int.MaxValue and var integer => (int)integer,
                _ => throw Unreadable(name)
            };

        /// <summary>Reads an integral number. JSON has one number type, so <c>2.0</c> is an integer.</summary>
        public long? Integer(string name)
        {
            if (Find(name) is not { } element)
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
            throw Unreadable(name);
        }

        /// <summary>A payload is JSON encoded in a string. One that is sent decoded is kept as its JSON text.</summary>
        public string? Payload() =>
            Find("payload") is { } payload
                ? payload.ValueKind == JsonValueKind.String ? payload.GetString() : payload.GetRawText()
                : null;

        /// <summary>Finds a member. One that is null reads as absent.</summary>
        JsonElement? Find(string name) =>
            Element.TryGetProperty(name, out var element) && element.ValueKind != JsonValueKind.Null
                ? element
                : null;

        UnreadableFieldException Unreadable(string name) => new($"{Path}{name}");
    }

#pragma warning disable CA1032, CA1064 // Never leaves this converter.
    sealed class UnreadableFieldException(string field) : Exception
#pragma warning restore CA1032, CA1064
    {
        public string Field { get; } = field;
    }
}
