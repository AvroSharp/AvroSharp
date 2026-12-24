using System;
using System.IO;
using System.Linq;
using AvroSharp.Containers;
using AvroSharp.Generic;
using AvroSharp.Schemas;

namespace AvroSharp.Tool;

/// <summary>
/// What <c>--fields</c> and <c>--filter</c> ask for, for one schema: the fields to read (those to write and those the
/// filter compares; the rest is skipped, not decoded), the test, and the values to write.
/// </summary>
internal sealed class ValueQuery
{
    private readonly FieldSelection? _dropped;

    /// <summary>Makes the query for a schema; a field it doesn't have is an error.</summary>
    /// <param name="schema">The schema of the values to choose from: the file's, or a reader's.</param>
    /// <param name="fields">The paths of the fields to write; null for all of them.</param>
    /// <param name="filter">The filter's text; null for none.</param>
    public ValueQuery(AvroSchema schema, string[]? fields, string? filter)
    {
        var parsed = filter is null ? null : new ValueFilter(filter);
        Write = Read = schema;
        if (fields is not null)
        {
            var selection = FieldSelection.Of(fields);
            Write = Read = selection.Project(schema);
            var needed = FieldSelection.Of(fields.Concat(parsed?.Paths ?? []));
            if (!string.Equals(needed.ToString(), selection.ToString(), StringComparison.Ordinal))
            {
                Read = needed.Project(schema);
                _dropped = selection;
            }
        }

        Test = parsed?.Bind(Read) ?? (_ => true);
    }

    /// <summary>Gets the schema to read the values with.</summary>
    public AvroSchema Read { get; }

    /// <summary>Gets the schema of the values to write.</summary>
    public AvroSchema Write { get; }

    /// <summary>Gets the filter's test, of a value as it was read.</summary>
    public Func<AvroValue, bool> Test { get; }

    /// <summary>The value to write: without the fields that only the filter needed.</summary>
    public AvroValue Select(AvroValue value) => _dropped is null ? value : _dropped.Project(value, Write);

    /// <summary>Opens a file with the query that its schema makes.</summary>
    public static AvroFileReader<AvroValue> Open(Stream input, AvroFileReaderOptions options, Func<AvroSchema, ValueQuery> create, out ValueQuery query)
    {
        ValueQuery? created = null;
        var reader = AvroFileReader.Open<AvroValue>(
            input,
            writerSchema =>
            {
                created = create(writerSchema);
                return GenericDatumReader.Create(writerSchema, created.Read).Read;
            },
            options);
        query = created!;
        return reader;
    }
}
