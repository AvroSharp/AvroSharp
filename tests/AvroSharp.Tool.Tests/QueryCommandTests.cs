using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AvroSharp.Containers;
using AvroSharp.Generic;
using AvroSharp.Schemas;

namespace AvroSharp.Tool.Tests;

/// <summary><c>--fields</c>, <c>--filter</c> and CSV in <c>avrosharp file ...</c> (#307).</summary>
public class QueryCommandTests
{
    private const string People = """
        {"type":"record","name":"Person","namespace":"n","doc":"One.","fields":[
          {"name":"id","type":"int"},
          {"name":"name","type":["null","string"],"default":null},
          {"name":"active","type":"boolean","default":true},
          {"name":"score","type":"double","default":0},
          {"name":"level","type":{"type":"enum","name":"Level","symbols":["LOW","HIGH"]},"default":"LOW"},
          {"name":"born","type":{"type":"int","logicalType":"date"},"default":0},
          {"name":"price","type":{"type":"bytes","logicalType":"decimal","precision":9,"scale":2},"default":""},
          {"name":"home","type":["null",{"type":"record","name":"Address","fields":[{"name":"city","type":"string"},{"name":"zip","type":["null","string"]}]}],"default":null},
          {"name":"others","type":{"type":"array","items":"Address"},"default":[]},
          {"name":"parent","type":["null","Person"],"default":null}
        ]}
        """;

    private const string Csv = """
        id,name,active,score,level,born,price,home,others
        1,Ann,true,1.5,HIGH,1980-02-29,12.50,"{""city"":""Oslo"",""zip"":null}","[{""city"":""Rome"",""zip"":{""string"":""1""}}]"
        2,,false,-2,LOW,1969-12-31,-0.01,,[]
        3,"",true,NaN,LOW,2026-12-24,0.00,"{""city"":""Bergen"",""zip"":{""string"":""5""}}",[]

        """;

    [Test]
    public async Task Csv_IsWrittenBackAsItWasRead()
    {
        using var tool = new ToolRunner();
        var file = Write(tool);

        var (result, csv) = ToolRunner.RunWithStreams([], "file", "tocsv", file, "--fields", "id,name,active,score,level,born,price,home,others");

        await Assert.That(result.Error).IsEmpty();
        await Assert.That(Encoding.UTF8.GetString(csv)).IsEqualTo(Csv.ReplaceLineEndings("\n"));
    }

    [Test]
    public async Task ToJson_Fields_KeepsOnlyThose_InTheirOrder()
    {
        using var tool = new ToolRunner();
        var file = Write(tool);

        var result = ToolRunner.Run("file", "tojson", file, "--fields", "home.city, id,others.city", "--filter", "born < '2000-01-01' and not active or name == ''");

        await Assert.That(result.Error).IsEmpty();
        await Assert.That(result.Output.ReplaceLineEndings("\n")).IsEqualTo("""
            {"home":null,"id":2,"others":[]}
            {"home":{"n.Address":{"city":"Bergen"}},"id":3,"others":[]}

            """.ReplaceLineEndings("\n"));
    }

    /// <summary>The same record whole and in two parts: each form is a type of its own, and the values resolve.</summary>
    [Test]
    public async Task Cat_Fields_DefinesARecordForEachFormOfIt()
    {
        using var tool = new ToolRunner();
        var schema = tool.Write("s.avsc", People);
        var json = tool.Write("s.json", """
            {"id":1,"name":null,"active":true,"score":0.0,"level":"LOW","born":0,"price":"","home":{"n.Address":{"city":"a","zip":{"string":"b"}}},"others":[{"city":"c","zip":null}],
             "parent":{"n.Person":{"id":2,"name":null,"active":true,"score":0.0,"level":"LOW","born":0,"price":"","home":{"n.Address":{"city":"d","zip":null}},"others":[],"parent":null}}}
            """);
        await Assert.That(ToolRunner.Run("file", "fromjson", json, "-s", schema, "-o", tool.PathOf("in.avro")).ExitCode).IsEqualTo(0);

        var result = ToolRunner.Run("file", "cat", tool.PathOf("in.avro"), "--fields", "id,home.zip,others.city,parent.home", "-o", tool.PathOf("out.avro"));

        await Assert.That(result.Error).IsEmpty();
        await Assert.That(ToolRunner.Run("file", "getschema", tool.PathOf("out.avro")).Output.Trim()).IsEqualTo(
            """{"type":"record","name":"Person","namespace":"n","doc":"One.","fields":[{"name":"id","type":"int"},"""
            + """{"name":"home","type":["null",{"type":"record","name":"Address_2","fields":[{"name":"zip","type":["null","string"]}],"aliases":["Address"]}],"default":null},"""
            + """{"name":"others","type":{"type":"array","items":{"type":"record","name":"Address_3","fields":[{"name":"city","type":"string"}],"aliases":["Address"]}}},"""
            + """{"name":"parent","type":["null",{"type":"record","name":"Person_2","doc":"One.","fields":[{"name":"home","type":["null",{"type":"record","name":"Address","fields":[{"name":"city","type":"string"},{"name":"zip","type":["null","string"]}]}],"default":null}],"aliases":["Person"]}],"default":null}]}""");
        await Assert.That(ToolRunner.Run("file", "tojson", tool.PathOf("out.avro")).Output.Trim()).IsEqualTo(
            """{"id":1,"home":{"n.Address_2":{"zip":{"string":"b"}}},"others":[{"city":"c"}],"parent":{"n.Person_2":{"home":{"n.Address":{"city":"d","zip":null}}}}}""");
    }

    [Test]
    public async Task Cat_FiltersBeforeOffsetAndLimit_AcrossFiles()
    {
        using var tool = new ToolRunner();
        var file = Write(tool);

        var result = ToolRunner.Run("file", "cat", file, file, "--filter", "active", "--fields", "name,id", "--offset", "1", "--limit", "2", "-o", tool.PathOf("out.avro"));

        await Assert.That(result.Error).IsEmpty();
        await Assert.That(ToolRunner.Run("file", "tojson", tool.PathOf("out.avro")).Output.ReplaceLineEndings("\n"))
            .IsEqualTo("{\"name\":{\"string\":\"\"},\"id\":3}\n{\"name\":{\"string\":\"Ann\"},\"id\":1}\n");
    }

    [Test]
    [Arguments("id == 1", 1)]
    [Arguments("id != 1", 2)]
    [Arguments("id >= 1.5", 2)]
    [Arguments("name == null", 1)]
    [Arguments("name != null", 2)]
    [Arguments("name != 'Ann'", 2)]
    [Arguments("name < 'B'", 2)]
    [Arguments("name contains 'n' and name startswith \"A\"", 1)]
    [Arguments("active", 2)]
    [Arguments("active == false or id == 1", 2)]
    [Arguments("not (active == false or id == 1)", 1)]
    [Arguments("score < 0", 1)]
    [Arguments("score != 1.5", 2)]
    [Arguments("score > -1e3", 2)]
    [Arguments("level == 'HIGH'", 1)]
    [Arguments("born <= '1980-02-29'", 2)]
    [Arguments("born == -1", 1)]
    [Arguments("price > 0", 1)]
    [Arguments("price == 12.5", 1)]
    [Arguments("home.city == 'Oslo'", 1)]
    [Arguments("home == null", 1)]
    [Arguments("home.zip == null", 2)]
    [Arguments("`home`.city", -1)]
    [Arguments("`home.city` != 'it''s'", 3)]
    public async Task Filter_Counts(string filter, int expected)
    {
        using var tool = new ToolRunner();
        var file = Write(tool);

        var result = ToolRunner.Run("file", "count", file, "--filter", filter);

        await Assert.That(result.ExitCode).IsEqualTo(expected < 0 ? 1 : 0);
        await Assert.That(result.Output.Trim()).IsEqualTo(expected < 0 ? string.Empty : expected.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Test]
    [Arguments("agee > 1", "The record n.Person has no field 'agee'. Its fields: id, name,")]
    [Arguments("id > 'x'", "--filter: 'id' is of type int, which can't be compared with x.")]
    [Arguments("id", "--filter: 'id' is of type int, which can't be compared with true.")]
    [Arguments("name > null", "--filter: null can be compared with == and != only")]
    [Arguments("level == 'MID'", "--filter: 'MID' is not a symbol of 'level', whose symbols are LOW, HIGH.")]
    [Arguments("born > 'today'", "--filter: 'today' is not a value of 'born', which is of type date.")]
    [Arguments("others.city == 'x'", "'others' is not a record, so it has no single value 'others.city'.")]
    [Arguments("id = 1", "--filter: equality is ==, at '= 1'.")]
    [Arguments("id == 1 and", "--filter: expected a field, at the end.")]
    [Arguments("(id == 1", "--filter: expected ')', at the end.")]
    [Arguments("id == 1 2", "--filter: expected 'and', 'or' or the end, at '2'.")]
    [Arguments("name == 'x", "--filter: no closing ', at ''x'.")]
    [Arguments("id == 0x10", "--filter: expected a number, a 'string', true, false or null, at '0x10'.")]
    public async Task Filter_ThatIsWrong_IsAnErrorBeforeAnythingIsRead(string filter, string message)
    {
        using var tool = new ToolRunner();
        var file = Write(tool);

        var result = ToolRunner.Run("file", "tojson", file, "--filter", filter);

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Output).IsEmpty();
        await Assert.That(result.Error).Contains(message);
    }

    [Test]
    [Arguments("id,", "'id,' is not a list of fields")]
    [Arguments("id.x", "'x' can't be chosen from a value of type int: only records have fields.")]
    [Arguments("nope", "The record n.Person has no field 'nope'.")]
    public async Task Fields_ThatAreWrong_AreErrors(string fields, string message)
    {
        using var tool = new ToolRunner();

        var result = ToolRunner.Run("file", "tojson", Write(tool), "--fields", fields);

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains(message);
    }

    /// <summary>Random values of a flat schema with every kind of text, through CSV and back, by standard input and output.</summary>
    [Test]
    [Arguments(1, true)]
    [Arguments(2, true)]
    [Arguments(3, false)]
    [Arguments(4, false)]
    public async Task RandomValues_RoundTripThroughCsv(int seed, bool inDotNetRange)
    {
        using var tool = new ToolRunner();
        var schemaText = """
            {"type":"record","name":"R","fields":[
              {"name":"s","type":"string"},{"name":"os","type":["null","string"]},{"name":"so","type":["string","null"]},{"name":"i","type":["null","int"]},{"name":"l","type":"long"},
              {"name":"f","type":"float"},{"name":"d","type":["null","double"]},{"name":"b","type":"boolean"},{"name":"y","type":["null","bytes"]},
              {"name":"x","type":{"type":"fixed","name":"F","size":3}},{"name":"e","type":{"type":"enum","name":"E","symbols":["A","B"]}},{"name":"n","type":"null"},
              {"name":"date","type":{"type":"int","logicalType":"date"}},{"name":"tm","type":{"type":"int","logicalType":"time-millis"}},{"name":"tu","type":{"type":"long","logicalType":"time-micros"}},
              {"name":"ts","type":{"type":"long","logicalType":"timestamp-millis"}},{"name":"tsu","type":["null",{"type":"long","logicalType":"timestamp-micros"}]},{"name":"tsn","type":{"type":"long","logicalType":"timestamp-nanos"}},
              {"name":"lt","type":{"type":"long","logicalType":"local-timestamp-millis"}},{"name":"ltu","type":{"type":"long","logicalType":"local-timestamp-micros"}},{"name":"ltn","type":{"type":"long","logicalType":"local-timestamp-nanos"}},
              {"name":"us","type":{"type":"string","logicalType":"uuid"}},{"name":"uf","type":{"type":"fixed","name":"U","size":16,"logicalType":"uuid"}},
              {"name":"db","type":{"type":"bytes","logicalType":"decimal","precision":30,"scale":4}},{"name":"df","type":{"type":"fixed","name":"D","size":12,"logicalType":"decimal","precision":20,"scale":2}},
              {"name":"u","type":["null","string","long"]},{"name":"a","type":["null",{"type":"array","items":"string"}]},{"name":"m","type":{"type":"map","values":"int"}}
            ]}
            """;
        var schema = AvroSchema.Parse(schemaText);
        var random = new AvroRandomData(seed, new AvroRandomDataOptions { LogicalValuesInDotNetRange = inDotNetRange });
        string[] texts = ["", " ", "a,b", "\"", "\"\"", "\r\n", "\n", "\r", "x\ry", " lead", "\ufeffbom", "é漢😀", "null", ",", "\t"];
        var values = Enumerable.Range(0, 200).Select(i =>
        {
            var value = random.Next(schema);
            value.AsRecord()["s"] = texts[i % texts.Length];
            value.AsRecord()["os"] = i % 4 == 0 ? AvroValue.Null : texts[(i / 4) % texts.Length];
            return value;
        }).ToArray();
        using var container = new MemoryStream();
        using (var writer = AvroFileWriter.CreateGeneric(container, schema, new AvroFileWriterOptions { LeaveOpen = true }))
        {
            foreach (var value in values)
            {
                writer.Write(value);
            }
        }

        var (written, csv) = ToolRunner.RunWithPipe(container.ToArray(), 7, "file", "tocsv", "-");
        await Assert.That(written.Error).IsEmpty();
        var (read, file) = ToolRunner.RunWithPipe(csv, 5, "file", "fromcsv", "-", "-s", tool.Write("r.avsc", schemaText), "-o", "-");
        await Assert.That(read.Error).IsEmpty();

        using var reader = AvroFileReader.OpenGeneric(new MemoryStream(file));
        var back = reader.ReadAll().ToArray();
        await Assert.That(back.Length).IsEqualTo(values.Length);
        for (var i = 0; i < back.Length; i++)
        {
            await Assert.That(back[i]).IsEqualTo(values[i]);
        }
    }

    [Test]
    public async Task OneColumn_KeepsNullsAndEmptyStrings_WithoutAHeader()
    {
        using var tool = new ToolRunner();
        var schema = tool.Write("s.avsc", """{"type":"record","name":"R","fields":[{"name":"s","type":["null","string"]}]}""");

        var result = ToolRunner.Run("file", "fromcsv", tool.Write("s.csv", "\n\"\"\na\r\n\n"), "--no-header", "-s", schema, "-o", tool.PathOf("s.avro"));
        await Assert.That(result.Error).IsEmpty();
        var (_, csv) = ToolRunner.RunWithStreams([], "file", "tocsv", tool.PathOf("s.avro"), "--no-header");

        await Assert.That(Encoding.UTF8.GetString(csv)).IsEqualTo("\n\"\"\na\n\n");
    }

    [Test]
    [Arguments("", "The CSV file is empty")]
    [Arguments("id,nope\n1,2\n", "The record n.Person has no field 'nope'.")]
    [Arguments("id,id\n1,2\n", "has the column 'id' more than once")]
    [Arguments("name\nx\n", "no column for the field 'id', which has no default")]
    [Arguments("id,name\n1,\"a\nb\"\n1\n", "Line 4: 1 cells, where there are 2 columns.")]
    [Arguments("id,name\n1,a\nx,b\n", "Line 3, column 'id': 'x' is not a value of type int.")]
    [Arguments("id,name\n,b\n", "Line 2, column 'id': an empty cell is not a value of type int.")]
    [Arguments("id,price\n1,1.234\n", "Line 2, column 'price': '1.234' is not a value of type decimal.")]
    [Arguments("id,others\n1,x\n", "Line 2, column 'others': 'x' is not a value of type array, which is written as Avro JSON.")]
    [Arguments("id,name\n1,\"a\"b\n", "Line 2: 'b' after the closing quote")]
    [Arguments("id,name\n1,\"a\n\n", "Line 2: a quoted cell that starts here has no closing quote.")]
    public async Task FromCsv_ReportsTheLineAndColumn(string csv, string message)
    {
        using var tool = new ToolRunner();

        var result = ToolRunner.Run("file", "fromcsv", tool.Write("s.csv", csv), "-s", tool.Write("s.avsc", People), "-o", tool.PathOf("s.avro"));

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains(message);
        await Assert.That(File.Exists(tool.PathOf("s.avro"))).IsFalse();
    }

    /// <summary>A field left out is skipped, not decoded: a value that is not valid is no error.</summary>
    [Test]
    public async Task FieldsLeftOut_AreNotDecoded()
    {
        var schema = AvroSchema.Parse("""{"type":"record","name":"R","fields":[{"name":"bad","type":"boolean"},{"name":"id","type":"int"}]}""");
        using var container = new MemoryStream();
        using (var writer = AvroFileWriter.Create<int>(container, schema, (ref AvroSharp.IO.AvroWriter w, int id) =>
        {
            w.WriteInt(7);
            w.WriteInt(id);
        }, new AvroFileWriterOptions { LeaveOpen = true }))
        {
            writer.Write(7);
        }

        var (all, _) = ToolRunner.RunWithStreams(container.ToArray(), "file", "tojson", "-");
        var (some, _) = ToolRunner.RunWithStreams(container.ToArray(), "file", "tojson", "-", "--fields", "id", "--filter", "id == 7");

        await Assert.That(all.ExitCode).IsEqualTo(1);
        await Assert.That(some.Output.Trim()).IsEqualTo("""{"id":7}""");
    }

    private static string Write(ToolRunner tool)
    {
        var result = ToolRunner.Run("file", "fromcsv", tool.Write("people.csv", Csv), "-s", tool.Write("people.avsc", People), "-o", tool.PathOf("people.avro"));
        return result.ExitCode == 0 ? tool.PathOf("people.avro") : throw new InvalidOperationException(result.Error);
    }
}
