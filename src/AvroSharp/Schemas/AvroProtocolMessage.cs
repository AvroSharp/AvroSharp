using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AvroSharp.Schemas;

/// <summary>
/// A message of an <see cref="AvroProtocol"/>: a request, made of parameters, and its response and errors, as in
/// Apache Avro Java's <c>Protocol.Message</c>.
/// </summary>
/// <remarks>
/// Every two-way message may also fail with the protocol's system error, a <c>string</c>, which
/// <see cref="Errors"/> does not list and the JSON does not write.
/// </remarks>
public sealed class AvroProtocolMessage
{
    private static readonly IReadOnlyDictionary<string, JsonElement> s_noProperties = new Dictionary<string, JsonElement>(0, StringComparer.Ordinal);

    /// <summary>Initializes a message.</summary>
    /// <param name="name">The message's name, unique in its protocol.</param>
    /// <param name="doc">Its documentation, or <see langword="null"/>.</param>
    /// <param name="request">The request's parameters, in order; each has a field's attributes.</param>
    /// <param name="response">The response's schema: <c>null</c> for a one-way message.</param>
    /// <param name="errors">The <c>error</c> records it may fail with, besides the system error, or <see langword="null"/> for none.</param>
    /// <param name="oneWay">Whether the message is one-way: it has no response and no errors.</param>
    /// <param name="properties">Custom properties, or <see langword="null"/>.</param>
    /// <exception cref="AvroSchemaException">
    /// Two parameters have one name, an error is not an <c>error</c> record or is listed twice, or a one-way message
    /// has a response other than <c>null</c> or errors.
    /// </exception>
    public AvroProtocolMessage(
        string name,
        string? doc,
        IEnumerable<RecordField> request,
        AvroSchema response,
        IEnumerable<RecordSchema>? errors = null,
        bool oneWay = false,
        IReadOnlyDictionary<string, JsonElement>? properties = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);

        if (name.Length == 0)
        {
            throw new AvroSchemaException("A message must have a name.");
        }

        Name = name;
        Doc = doc;
        Request = [.. request.Select(p => p ?? throw new ArgumentException("A parameter is null.", nameof(request)))];
        Response = response;
        Errors = errors is null ? [] : [.. errors.Select(e => e ?? throw new ArgumentException("An error is null.", nameof(errors)))];
        OneWay = oneWay;
        Properties = properties is null || properties.Count == 0 ? s_noProperties : properties;

        var parameters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in Request)
        {
            if (!parameters.Add(parameter.Name))
            {
                throw new AvroSchemaException($"Message '{name}' has two parameters named '{parameter.Name}'.");
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var error in Errors)
        {
            if (!error.IsError)
            {
                throw new AvroSchemaException($"Message '{name}' lists '{error.FullName}' as an error, but it is a record, not an error.");
            }

            if (!seen.Add(error.FullName))
            {
                throw new AvroSchemaException($"Message '{name}' lists the error '{error.FullName}' twice.");
            }
        }

        if (oneWay && (response.Type != AvroSchemaType.Null || Errors.Count > 0))
        {
            throw new AvroSchemaException($"One-way message '{name}' must have a null response and no errors.");
        }
    }

    /// <summary>Gets the message's name.</summary>
    public string Name { get; }

    /// <summary>Gets the message's documentation, or <see langword="null"/>.</summary>
    public string? Doc { get; }

    /// <summary>Gets the request's parameters, in order.</summary>
    public IReadOnlyList<RecordField> Request { get; }

    /// <summary>Gets the response's schema.</summary>
    public AvroSchema Response { get; }

    /// <summary>Gets the <c>error</c> records the message may fail with, besides the system error (a <c>string</c>).</summary>
    public IReadOnlyList<RecordSchema> Errors { get; }

    /// <summary>Gets whether the message is one-way.</summary>
    public bool OneWay { get; }

    /// <summary>Gets the custom properties.</summary>
    public IReadOnlyDictionary<string, JsonElement> Properties { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Name}({string.Join(", ", Request.Select(p => p.Name))})";
}
