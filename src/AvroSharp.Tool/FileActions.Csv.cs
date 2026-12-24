using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AvroSharp.Containers;
using AvroSharp.Generic;
using AvroSharp.Schemas;

namespace AvroSharp.Tool;

/// <summary>The <c>file tocsv</c> and <c>file fromcsv</c> commands.</summary>
internal sealed partial class FileActions
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public int ToCsv(string file, string? fields, string? filter, bool header, string outputPath) => Run(() =>
    {
        var paths = fields is null ? null : FieldSelection.ParsePaths(fields);
        using var input = OpenInput(file);
        using var reader = ValueQuery.Open(input, s_readerOptions, schema => new ValueQuery(schema, paths, filter), out var query);
        if (query.Read is not RecordSchema record)
        {
            throw new AvroException($"The file's values are not records but {query.Read.ToJson()}: a CSV file has a column for each field.");
        }

        var columns = (paths ?? record.Fields.Select(field => field.Name)).Select(path => new FieldPath(record, path)).ToList();
        var formats = columns.ConvertAll(column => new CsvColumn(column.Path, column.Schema));
        using var output = new StreamWriter(OpenOutput(outputPath), s_utf8);
        if (header)
        {
            CsvText.WriteRow(output, columns.Select(column => column.Path));
        }

        foreach (var value in reader.ReadAll().Where(query.Test))
        {
            CsvText.WriteRow(output, columns.Select((column, i) => formats[i].Format(column.Get(value))));
        }
    });

    public int FromCsv(string csvPath, string schemaPath, bool header, string outputPath, AvroCodec codec) => Run(() =>
    {
        if (ReadSchema(schemaPath) is not RecordSchema schema)
        {
            throw new AvroException("The schema is not a record: a CSV file has a column for each field.");
        }

        using var input = new StreamReader(OpenInput(csvPath), s_utf8);
        using var rows = CsvText.ReadRows(input).GetEnumerator();
        var positions = Enumerable.Range(0, schema.Fields.Count).ToArray();
        if (header)
        {
            positions = rows.MoveNext() ? Columns(schema, rows.Current.Cells) : throw new AvroException("The CSV file is empty: it has no header line. With --no-header, its columns are the schema's fields in order.");
        }

        var columns = Array.ConvertAll(positions, position => new CsvColumn(schema.Fields[position].Name, schema.Fields[position].Schema));
        using var output = OpenOutput(outputPath);
        using var writer = AvroFileWriter.CreateGeneric(output, schema, new AvroFileWriterOptions { Codec = codec, LeaveOpen = true });
        while (rows.MoveNext())
        {
            var (line, cells) = rows.Current;
            if (cells.Count == 1 && cells[0].IsNull && columns.Length > 1)
            {
                continue;
            }

            writer.Write(ReadRow(schema, line, cells, positions, columns));
        }
    });

    private static AvroValue ReadRow(RecordSchema schema, int line, List<CsvCell> cells, int[] positions, CsvColumn[] columns)
    {
        if (cells.Count != columns.Length)
        {
            throw new AvroException($"Line {line}: {cells.Count} cells, where there are {columns.Length} columns.");
        }

        // Fields without a column get their defaults.
        var record = new GenericRecordBuilder(schema);
        for (var i = 0; i < columns.Length; i++)
        {
            try
            {
                record.Set(positions[i], columns[i].Parse(cells[i]));
            }
            catch (AvroException ex)
            {
                throw new AvroException($"Line {line}, {ex.Message}", ex);
            }
        }

        return record.Build();
    }

    // The field of each column of the header line.
    private static int[] Columns(RecordSchema schema, List<CsvCell> header)
    {
        var positions = header.Select(cell => FieldSelection.FindField(schema, cell.Text)).ToArray();
        var repeated = positions.GroupBy(position => position).FirstOrDefault(group => group.Count() > 1);
        if (repeated is not null)
        {
            throw new AvroException($"The header line has the column '{schema.Fields[repeated.Key].Name}' more than once.");
        }

        if (schema.Fields.Where((field, i) => field.DefaultValue is null && !positions.Contains(i)).FirstOrDefault() is { } missing)
        {
            throw new AvroException($"The header line has no column for the field '{missing.Name}', which has no default.");
        }

        return positions;
    }
}
