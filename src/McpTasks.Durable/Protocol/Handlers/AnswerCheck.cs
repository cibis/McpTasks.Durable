using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

#pragma warning disable MCP9005 // Sampling and roots are deprecated, and a tool can still ask for them.

namespace McpTasks.Durable.Protocol.Handlers;

/// <summary>
/// Whether an answer of <c>tasks/update</c> fits the input request it answers: the result type of the
/// request's method and, for a form elicitation, the requested schema. Only what MCP 2026-07-28 states
/// is checked. The problem texts name no value the client sent.
/// </summary>
/// <remarks>PRO-034</remarks>
internal static class AnswerCheck
{
    /// <param name="request">The input request as stored.</param>
    /// <param name="answer">The answer as sent; <c>default</c> for JSON <c>null</c>.</param>
    /// <returns>What is wrong with the answer, or null when nothing is.</returns>
    /// <remarks>PRO-034</remarks>
    public static string? Problem(ReadOnlyMemory<byte> request, JsonElement answer)
    {
        using var document = JsonDocument.Parse(request);
        var method = Text(document.RootElement, "method");
        var parameters = Member(document.RootElement, "params");
        if (method is not (RequestMethods.ElicitationCreate
                or RequestMethods.SamplingCreateMessage
                or RequestMethods.RootsList))
        {
            return null;
        }

        if (answer.ValueKind != JsonValueKind.Object)
        {
            return "the answer is not an object.";
        }

        return method switch
        {
            RequestMethods.ElicitationCreate => Elicitation(parameters, answer),
            RequestMethods.SamplingCreateMessage => Sampling(answer),
            _ => Roots(answer),
        };
    }

    private static string? Elicitation(JsonElement parameters, JsonElement answer)
    {
        var action = Text(answer, "action");
        if (action is not ("accept" or "decline" or "cancel"))
        {
            return "'action' must be 'accept', 'decline' or 'cancel'.";
        }

        var content = Member(answer, "content");
        if (content.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
        {
            return "'content' must be an object.";
        }

        // Only an accepted form has content the request describes.
        var schema = Member(parameters, "requestedSchema");
        if (action != "accept" || Text(parameters, "mode") == "url" || schema.ValueKind != JsonValueKind.Object)
        {
            return Readable<ElicitResult>(answer, "an elicitation result");
        }

        var submitted = content.ValueKind == JsonValueKind.Object;
        var required = Member(schema, "required");
        if (required.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in required.EnumerateArray())
            {
                if (name.ValueKind == JsonValueKind.String
                    && (!submitted || !content.TryGetProperty(name.GetString()!, out _)))
                {
                    return $"'content' lacks the required property '{name.GetString()}'.";
                }
            }
        }

        if (submitted)
        {
            var properties = Member(schema, "properties");
            foreach (var value in content.EnumerateObject())
            {
                if (!IsContentValue(value.Value))
                {
                    return "each value of 'content' must be a string, a number, a boolean or an array of strings.";
                }

                var property = Member(properties, value.Name);
                if (property.ValueKind == JsonValueKind.Object && Property(property, value.Value) is { } problem)
                {
                    return $"the content property '{value.Name}' {problem}.";
                }
            }
        }

        return Readable<ElicitResult>(answer, "an elicitation result");
    }

    private static bool IsContentValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => true,
        JsonValueKind.Array => value.EnumerateArray().All(static item => item.ValueKind == JsonValueKind.String),
        _ => false,
    };

    // The restricted schema of form mode. "format" is not checked: JSON Schema makes it an annotation.
    private static string? Property(JsonElement schema, JsonElement value) => Text(schema, "type") switch
    {
        "string" => String(schema, value),
        "number" => Number(schema, value, wholeOnly: false),
        "integer" => Number(schema, value, wholeOnly: true),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : "must be a boolean",
        "array" => Array(schema, value),
        _ => null,
    };

    private static string? String(JsonElement schema, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return "must be a string";
        }

        var text = value.GetString()!;

        // JSON Schema counts characters as code points.
        var length = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            length++;
        }

        if (Bound(schema, "minLength") is { } minimum && length < minimum.GetDouble())
        {
            return "is shorter than 'minLength'";
        }

        if (Bound(schema, "maxLength") is { } maximum && length > maximum.GetDouble())
        {
            return "is longer than 'maxLength'";
        }

        return IsOption(schema, "enum", "oneOf", text) ? null : "is not one of the offered values";
    }

    private static string? Number(JsonElement schema, JsonElement value, bool wholeOnly)
    {
        if (value.ValueKind != JsonValueKind.Number)
        {
            return "must be a number";
        }

        if (wholeOnly && !IsWhole(value))
        {
            return "must be an integer";
        }

        if (Bound(schema, "minimum") is { } minimum && Compare(value, minimum) < 0)
        {
            return "is less than 'minimum'";
        }

        return Bound(schema, "maximum") is { } maximum && Compare(value, maximum) > 0
            ? "is greater than 'maximum'"
            : null;
    }

    private static string? Array(JsonElement schema, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            return "must be an array";
        }

        var count = value.GetArrayLength();
        if (Bound(schema, "minItems") is { } minimum && count < minimum.GetDouble())
        {
            return "has fewer items than 'minItems'";
        }

        if (Bound(schema, "maxItems") is { } maximum && count > maximum.GetDouble())
        {
            return "has more items than 'maxItems'";
        }

        var items = Member(schema, "items");
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !IsOption(items, "enum", "anyOf", item.GetString()!))
            {
                return "has an item that is not one of the offered values";
            }
        }

        return null;
    }

    // True when the schema offers no list of values, or the text is in it.
    private static bool IsOption(JsonElement schema, string plain, string titled, string text)
    {
        var values = Member(schema, plain);
        if (values.ValueKind == JsonValueKind.Array
            && !values.EnumerateArray().Any(
                option => option.ValueKind == JsonValueKind.String && option.ValueEquals(text)))
        {
            return false;
        }

        var options = Member(schema, titled);
        return options.ValueKind != JsonValueKind.Array
            || options.EnumerateArray().Any(
                option => Member(option, "const") is { ValueKind: JsonValueKind.String } constant
                    && constant.ValueEquals(text));
    }

    private static bool IsWhole(JsonElement number) =>
        number.TryGetDecimal(out var exact)
            ? exact == decimal.Truncate(exact)
            : double.IsInteger(number.GetDouble());

    private static int Compare(JsonElement number, JsonElement bound) =>
        number.TryGetDecimal(out var left) && bound.TryGetDecimal(out var right)
            ? left.CompareTo(right)
            : number.GetDouble().CompareTo(bound.GetDouble());

    private static string? Sampling(JsonElement answer)
    {
        if (Text(answer, "role") is not ("user" or "assistant"))
        {
            return "'role' must be 'user' or 'assistant'.";
        }

        if (Text(answer, "model") is null)
        {
            return "'model' must be a string.";
        }

        var content = Member(answer, "content");
        var blocks = content.ValueKind switch
        {
            JsonValueKind.Object => true,
            JsonValueKind.Array => content.EnumerateArray().All(static item => item.ValueKind == JsonValueKind.Object),
            _ => false,
        };

        return blocks
            ? Readable<CreateMessageResult>(answer, "a sampling result")
            : "'content' must be a content block or an array of content blocks.";
    }

    private static string? Roots(JsonElement answer)
    {
        var roots = Member(answer, "roots");
        return roots.ValueKind == JsonValueKind.Array
            && roots.EnumerateArray().All(static root => Text(root, "uri") is not null)
                ? Readable<ListRootsResult>(answer, "a roots result")
                : "'roots' must be an array of objects with a string 'uri'.";
    }

    // What the SDK cannot read would reach the tool as a failure, with the question used up.
    private static string? Readable<TResult>(JsonElement answer, string kind)
    {
        try
        {
            _ = answer.Deserialize(McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(TResult)));
            return null;
        }
        catch (Exception exception)
            when (exception is JsonException or NotSupportedException or ArgumentException or FormatException)
        {
            return $"the answer is not {kind}.";
        }
    }

    private static JsonElement Member(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var member) ? member : default;

    private static string? Text(JsonElement element, string name) =>
        Member(element, name) is { ValueKind: JsonValueKind.String } member ? member.GetString() : null;

    private static JsonElement? Bound(JsonElement schema, string name) =>
        Member(schema, name) is { ValueKind: JsonValueKind.Number } member ? member : null;
}
