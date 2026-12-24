using System.Collections.Generic;
using System.Globalization;
using AvroSharp.Schemas;

namespace AvroSharp.CodeGen;

/// <summary>
/// Emits the statements that write and read one value, in schema order, calling <c>AvroWriter</c>/<c>AvroReader</c>
/// directly: no schema lookups, virtual calls or boxing (except for unions mapped to <c>object?</c>).
/// </summary>
/// <remarks>
/// The common shapes are one call to an <c>AvroGeneratedCode</c> helper: unions of <c>null</c> and a primitive or a
/// record, and arrays and maps of primitives, strings, bytes or records. The helpers are inlined (unions) or take
/// struct codecs the JIT specializes (collections), so the machine code stays that of inlined code while the generated
/// source stays small. Other shapes are emitted inline.
/// </remarks>
internal sealed class SerializerEmitter(CSharpNames names, TypeMapper types)
{
    private const string Support = "global::AvroSharp.Serialization.Generated.AvroGeneratedCode";
    private const string CollectionsMarshal = "global::System.Runtime.InteropServices.CollectionsMarshal";

    private int _next;

    /// <summary>Gets the C# type of a value of <paramref name="schema"/>.</summary>
    public string TypeOf(AvroSchema schema) => types.TypeOf(schema);

    /// <summary>
    /// The resolution plan's conversions that generated code performs itself for a field of <paramref name="schema"/>:
    /// numeric promotions into a plain number, and enum remapping. The plan transcodes any other difference.
    /// </summary>
    public IReadOnlyList<string> ResolvedConversions(AvroSchema schema) => schema switch
    {
        _ when types.Logical(schema) is not null => [],
        EnumSchema => ["EnumRemap"],
        ArraySchema array when types.Logical(array.Items) is null && array.Items is PrimitiveSchema => Promotions(array.Items.Type, "Items"),
        PrimitiveSchema => Promotions(schema.Type, string.Empty),
        _ => [],
    };

    /// <summary>Reads a writer value converted as <paramref name="conversion"/> (one of <see cref="ResolvedConversions"/>).</summary>
    public void ReadConverted(CodeWriter w, AvroSchema schema, string conversion, string target)
    {
        if (schema is EnumSchema enumSchema)
        {
            ReadEnum(w, enumSchema, "plan.MapEnum(step, reader.ReadEnum())", target);
            return;
        }

        var (read, writerItemSize) = conversion.EndsWith("FromInt", System.StringComparison.Ordinal) ? ("reader.ReadInt()", 1)
            : conversion.EndsWith("FromLong", System.StringComparison.Ordinal) ? ("reader.ReadLong()", 1)
            : ("reader.ReadFloat()", 4);
        if (schema is not ArraySchema array)
        {
            w.Line($"{target} = {read};");
            return;
        }

        // An array of promoted numbers: the writer's items, read one by one into the reader's list.
        var n = _next++;
        w.Open();
        w.Line($"var items{n} = new {TypeMapper.ListType}<{types.TypeOf(array.Items)}>();");
        w.Line($"int count{n};");
        w.Open($"while ((count{n} = {Support}.ReadBlockItemCount(ref reader, {Int(writerItemSize)}, items{n}.Count)) != 0)");
        w.Open($"if (items{n}.Count == 0)");
        w.Line($"items{n}.Capacity = {Support}.InitialCapacity(count{n});");
        w.Close();
        w.Open($"for (var i{n} = 0; i{n} < count{n}; i{n}++)");
        w.Line($"items{n}.Add({read});");
        w.Close();
        w.Close();
        w.Line($"{target} = {types.FromList(array, $"items{n}")};");
        w.Close();
    }

    // The writer types that promote to a reader number.
    private static string[] Promotions(AvroSchemaType reader, string prefix) => reader switch
    {
        AvroSchemaType.Long => [prefix + "FromInt"],
        AvroSchemaType.Float => [prefix + "FromInt", prefix + "FromLong"],
        AvroSchemaType.Double => [prefix + "FromInt", prefix + "FromLong", prefix + "FromFloat"],
        _ => [],
    };

    /// <summary>
    /// Writes <paramref name="expression"/>. <paramref name="field"/> (<c>Record.field</c>) names it in errors. With
    /// <paramref name="notNull"/>, the expression is known not to be null (a type pattern's variable), so it is not checked.
    /// </summary>
    public void Write(CodeWriter w, AvroSchema schema, string expression, string field, bool notNull = false)
    {
        // Logical types convert at the edge (AvroLogicalValues); every mapping is a non-nullable value type.
        if (types.Logical(schema) is { } logical)
        {
            w.Line(logical.Write(expression));
            return;
        }

        switch (schema)
        {
            case RecordSchema record:
                w.Line($"{names.SerializerHost(record)}.WriteCore(ref writer, {NotNull(expression, field, notNull || types.IsStruct(record))}, depth + 1);");
                break;
            case EnumSchema enumSchema when types.EnumMembers(enumSchema) is { } members:
                WriteEnumByName(w, enumSchema, members, expression, field);
                break;
            case EnumSchema enumSchema:
                // C# enums hold any number; only the symbols' ordinals are valid Avro.
                w.Line($"writer.WriteEnum({Support}.CheckEnumOrdinal((int){expression}, {Int(enumSchema.Symbols.Count)}, {CSharpNames.Literal(field)}));");
                break;
            case FixedSchema:
                w.Line($"writer.WriteFixed({(notNull ? expression : "(" + NotNull(expression, field) + ")")}.Value);");
                break;
            case ArraySchema or MapSchema when types.WriteBlockSizes:
                WriteSized(w, schema, expression, field, notNull);
                break;
            case ArraySchema array:
                WriteArray(w, array, expression, field, notNull);
                break;
            case MapSchema map:
                WriteMap(w, map, expression, field, notNull);
                break;
            case UnionSchema union:
                WriteUnion(w, union, expression, field);
                break;
            default:
                WritePrimitive(w, schema.Type, expression, field, notNull);
                break;
        }
    }

    /// <summary>
    /// Reads a value and assigns it to <paramref name="target"/>. With <paramref name="reuse"/>, a list, dictionary or
    /// record already held there is cleared and filled again instead of replaced (<c>IAvroReadable</c>).
    /// </summary>
    public void Read(CodeWriter w, AvroSchema schema, string target, bool reuse = false)
    {
        if (types.Logical(schema) is { } logical)
        {
            w.Line($"{target} = {logical.Read};");
            return;
        }

        switch (schema)
        {
            case RecordSchema record:
                w.Line($"{target} = {names.SerializerHost(record)}.ReadCore(ref reader, {(types.IsStruct(record) ? string.Empty : reuse ? target + ", " : "null, ")}depth + 1);");
                break;
            case EnumSchema enumSchema:
                ReadEnum(w, enumSchema, $"{Support}.ReadEnumOrdinal(ref reader, {Int(enumSchema.Symbols.Count)}, {CSharpNames.Literal(enumSchema.FullName)})", target);
                break;
            case FixedSchema fixedSchema:
                w.Line($"{target} = new {names.TypeName(fixedSchema)}({Support}.ReadFixedBytes(ref reader, {Int(fixedSchema.Size)}));");
                break;
            case ArraySchema array:
                ReadArray(w, array, target, reuse);
                break;
            case MapSchema map:
                ReadMap(w, map, target, reuse);
                break;
            case UnionSchema union:
                ReadUnion(w, union, target);
                break;
            default:
                w.Line($"{target} = {ReadPrimitive(schema.Type)};");
                break;
        }
    }

    // An enum whose values aren't the symbols' positions (#305): a switch between its members and the positions.
    private void WriteEnumByName(CodeWriter w, EnumSchema schema, IReadOnlyList<DeclaredEnumMember> members, string expression, string field)
    {
        var type = names.TypeName(schema);
        w.Open($"switch ({expression})");
        for (var i = 0; i < members.Count; i++)
        {
            if (members[i].IsDuplicate)
            {
                continue;
            }

            w.Line($"case {type}.{members[i].Name}:");
            w.Indent();
            w.Line($"writer.WriteEnum({Int(i)});");
            w.Line("break;");
            w.Outdent();
        }

        w.Line("default:");
        w.Indent();
        w.Line($"throw {Support}.EnumWithoutSymbol({expression}, {CSharpNames.Literal(field)});");
        w.Outdent();
        w.Close();
    }

    // The position is one of the symbols', so the last one is the default case, which assigns the target on every path.
    private void ReadEnum(CodeWriter w, EnumSchema schema, string position, string target)
    {
        var type = names.TypeName(schema);
        if (types.EnumMembers(schema) is not { } members)
        {
            w.Line($"{target} = ({type}){position};");
            return;
        }

        w.Open($"switch ({position})");
        for (var i = 0; i < members.Count; i++)
        {
            w.Line(i == members.Count - 1 ? "default:" : $"case {Int(i)}:");
            w.Indent();
            w.Line($"{target} = {type}.{members[i].Name};");
            w.Line("break;");
            w.Outdent();
        }

        w.Close();
    }

    private static string Int(int value) => value.ToString(CultureInfo.InvariantCulture);

    // The expression, or, unless it is known not to be null, the expression with a null check that names the field.
    private static string NotNull(string expression, string field, bool notNull = false) =>
        notNull ? expression : $"{expression} ?? throw {Support}.NullValue({CSharpNames.Literal(field)})";

    private static void WritePrimitive(CodeWriter w, AvroSchemaType type, string expression, string field, bool notNull)
    {
        switch (type)
        {
            case AvroSchemaType.Null:
                // Nothing is written for null.
                break;
            case AvroSchemaType.Boolean:
                w.Line($"writer.WriteBoolean({expression});");
                break;
            case AvroSchemaType.Int:
                w.Line($"writer.WriteInt({expression});");
                break;
            case AvroSchemaType.Long:
                w.Line($"writer.WriteLong({expression});");
                break;
            case AvroSchemaType.Float:
                w.Line($"writer.WriteFloat({expression});");
                break;
            case AvroSchemaType.Double:
                w.Line($"writer.WriteDouble({expression});");
                break;
            case AvroSchemaType.Bytes:
                w.Line($"writer.WriteBytes({NotNull(expression, field, notNull)});");
                break;
            default:
                w.Line($"writer.WriteString({NotNull(expression, field, notNull)});");
                break;
        }
    }

    private static string ReadPrimitive(AvroSchemaType type) => type switch
    {
        AvroSchemaType.Null => "null",
        AvroSchemaType.Boolean => "reader.ReadBoolean()",
        AvroSchemaType.Int => "reader.ReadInt()",
        AvroSchemaType.Long => "reader.ReadLong()",
        AvroSchemaType.Float => "reader.ReadFloat()",
        AvroSchemaType.Double => "reader.ReadDouble()",
        AvroSchemaType.Bytes => "reader.ReadBytes()",
        _ => "reader.ReadString()",
    };

    // The list helper for arrays of a fixed-width or varint primitive (bulk reads and writes), or null.
    private string? PrimitiveList(AvroSchema items) => items.Type switch
    {
        _ when items is not PrimitiveSchema || types.Logical(items) is not null => null,
        AvroSchemaType.Boolean => "BooleanList",
        AvroSchemaType.Int => "IntList",
        AvroSchemaType.Long => "LongList",
        AvroSchemaType.Float => "FloatList",
        AvroSchemaType.Double => "DoubleList",
        _ => null,
    };

    // An array or map with its size (#269): written as usual, by a static local function whose writer is a buffer's,
    // then written again as one sized block. The function's writer and depth shadow the method's (C# 8).
    private void WriteSized(CodeWriter w, AvroSchema schema, string expression, string field, bool notNull)
    {
        var n = _next++;
        w.Open();
        w.Line($"using var block{n} = global::AvroSharp.Serialization.Generated.AvroSizedBlock.Rent();");
        w.Line($"var inner{n} = block{n}.CreateWriter();");
        w.Line($"WriteSized{n}(ref inner{n}, {expression}, depth);");
        w.Line($"block{n}.WriteTo(ref writer, ref inner{n});");
        w.Open($"static void WriteSized{n}(ref global::AvroSharp.IO.AvroWriter writer, {types.Nullable(types.TypeOf(schema))} items, int depth)");
        if (schema is ArraySchema array)
        {
            WriteArray(w, array, "items", field, notNull);
        }
        else
        {
            WriteMap(w, (MapSchema)schema, "items", field, notNull);
        }

        w.Close();
        w.Close();
    }

    private void WriteArray(CodeWriter w, ArraySchema array, string expression, string field, bool notNull)
    {
        if (types.EntryOf(array) is { } entry)
        {
            WriteEntries(w, entry, expression, field, notNull);
            return;
        }

        if (PrimitiveList(array.Items) is { } list)
        {
            w.Line($"{Support}.Write{list}(ref writer, {expression}, {CSharpNames.Literal(field)});");
            return;
        }

        if (types.Serializer(array.Items) is { } codec)
        {
            w.Line($"{Support}.WriteList<{types.TypeOf(array.Items)}, {codec}>(ref writer, {expression}, {CSharpNames.Literal(field)}, depth + 1);");
            return;
        }

        var n = _next++;
        w.Open();

        // An array or another list is read through IReadOnlyList<T>, which has Count; only a List<T> has a span.
        var asList = types.CollectionOf(array) == CodeGenCollectionType.List;
        w.Line(asList
            ? $"var items{n} = {NotNull(expression, field, notNull)};"
            : $"global::System.Collections.Generic.IReadOnlyList<{types.TypeOf(array.Items)}> items{n} = {NotNull(expression, field, notNull)};");
        w.Open($"if (items{n}.Count > 0)");
        w.Line($"writer.WriteBlockCount(items{n}.Count);");

        // Over the list's span on .NET 8+, which needs C# 13 there: .NET 9 and 10 declare the span's enumerator with
        // ref struct interfaces, so a project pinned to C# 12 or earlier could not compile the loop (CS9202, #131).
        if (asList && types.LanguageVersion >= 13)
        {
            w.Directive("#if NET8_0_OR_GREATER");
            w.Line($"foreach (var item{n} in {CollectionsMarshal}.AsSpan(items{n}))");
            w.Directive("#else");
            w.Line($"foreach (var item{n} in items{n})");
            w.Directive("#endif");
        }
        else
        {
            w.Line($"foreach (var item{n} in items{n})");
        }

        w.Open();
        Write(w, array.Items, $"item{n}", field);
        w.Close();
        w.Close();
        w.Line("writer.WriteBlockEnd();");
        w.Close();
    }

    // A dictionary as an array of records of a key and a value, written inline: the record has no C# type.
    private void WriteEntries(CodeWriter w, RecordSchema entry, string expression, string field, bool notNull)
    {
        var n = _next++;
        w.Open();
        w.Line($"var map{n} = {NotNull(expression, field, notNull)};");
        w.Open($"if (map{n}.Count > 0)");
        w.Line($"writer.WriteBlockCount(map{n}.Count);");
        w.Open($"foreach (var entry{n} in map{n})");
        Write(w, entry.Fields[0].Schema, $"entry{n}.Key", field);
        Write(w, entry.Fields[1].Schema, $"entry{n}.Value", field);
        w.Close();
        w.Close();
        w.Line("writer.WriteBlockEnd();");
        w.Close();
    }

    private void WriteMap(CodeWriter w, MapSchema map, string expression, string field, bool notNull)
    {
        // The helper takes a dictionary; one declared as an interface is written inline.
        if (types.CollectionOf(map) == CodeGenCollectionType.List && types.Serializer(map.Values) is { } codec)
        {
            w.Line($"{Support}.WriteMap<{types.TypeOf(map.Values)}, {codec}>(ref writer, {expression}, {CSharpNames.Literal(field)}, depth + 1);");
            return;
        }

        var n = _next++;
        w.Open();
        w.Line($"var map{n} = {NotNull(expression, field, notNull)};");
        w.Open($"if (map{n}.Count > 0)");
        w.Line($"writer.WriteBlockCount(map{n}.Count);");
        w.Open($"foreach (var entry{n} in map{n})");
        w.Line($"writer.WriteString(entry{n}.Key);");
        Write(w, map.Values, $"entry{n}.Value", field);
        w.Close();
        w.Close();
        w.Line("writer.WriteBlockEnd();");
        w.Close();
    }

    private void WriteUnion(CodeWriter w, UnionSchema union, string expression, string field)
    {
        if (types.StructOf(union) is { } unionStruct)
        {
            WriteStructUnion(w, unionStruct, expression, field);
            return;
        }

        if (types.NullableHelper(union) is { } helper)
        {
            var branch = union.Branches[helper.ValueIndex];
            w.Line(helper.Suffix.Length == 0
                ? $"{Support}.WriteNullable<{types.TypeOf(branch)}, {types.Serializer(branch)}>(ref writer, {expression}, {Int(helper.ValueIndex)}, depth + 1);"
                : $"{Support}.WriteNullable{helper.Suffix}(ref writer, {expression}, {Int(helper.ValueIndex)});");
            return;
        }

        var (nullIndex, others) = TypeMapper.Classify(union);
        var n = _next++;
        if (types.DeclaredUnionType(union) is not null)
        {
            // A base class of the branches: chosen by the value's runtime type, even with one branch.
            WriteObjectUnion(w, union, expression, field, nullIndex, others, n);
        }
        else if (others.Count == 0)
        {
            w.Line($"writer.WriteUnionIndex({Int(nullIndex)});");
        }
        else if (others.Count == 1 && nullIndex < 0)
        {
            w.Line($"writer.WriteUnionIndex({Int(others[0])});");
            Write(w, union.Branches[others[0]], expression, field);
        }
        else if (others.Count == 1)
        {
            w.Open($"if ({expression} is {types.TypeOf(union.Branches[others[0]])} value{n})");
            w.Line($"writer.WriteUnionIndex({Int(others[0])});");
            Write(w, union.Branches[others[0]], $"value{n}", field, notNull: true);
            w.Close();
            w.Open("else");
            w.Line($"writer.WriteUnionIndex({Int(nullIndex)});");
            w.Close();
        }
        else
        {
            WriteObjectUnion(w, union, expression, field, nullIndex, others, n);
        }
    }

    // A union struct: its Index is the branch.
    private void WriteStructUnion(CodeWriter w, UnionStruct union, string expression, string field)
    {
        var n = _next++;
        w.Open();
        w.Line($"var union{n} = {expression};");
        w.Open($"switch (union{n}.Index)");
        if (union.NullIndex >= 0)
        {
            w.Line($"case {Int(union.NullIndex)}:");
            w.Indent();
            w.Line($"writer.WriteUnionIndex({Int(union.NullIndex)});");
            w.Line("break;");
            w.Outdent();
        }

        foreach (var each in union.Cases)
        {
            w.Line($"case {Int(each.Index)}:");
            w.Open();
            w.Line($"writer.WriteUnionIndex({Int(each.Index)});");
            w.Line($"var value{n}_{Int(each.Index)} = union{n}.As{each.Name};");
            Write(w, union.Schema.Branches[each.Index], $"value{n}_{Int(each.Index)}", field, notNull: true);
            w.Line("break;");
            w.Close();
        }

        w.Line("default:");
        w.Indent();
        w.Line($"throw {Support}.UnionValueMissing({CSharpNames.Literal(field)});");
        w.Outdent();
        w.Close();
        w.Close();
    }

    // object?: the branch is chosen from the value's runtime type.
    private void WriteObjectUnion(CodeWriter w, UnionSchema union, string expression, string field, int nullIndex, List<int> others, int n)
    {
        w.Open($"switch ({expression})");
        if (nullIndex >= 0)
        {
            w.Line("case null:");
            w.Indent();
            w.Line($"writer.WriteUnionIndex({Int(nullIndex)});");
            w.Line("break;");
            w.Outdent();
        }

        foreach (var index in others)
        {
            var branch = union.Branches[index];
            w.Line($"case {types.TypeOf(branch)} value{n}_{Int(index)}:");
            w.Indent();
            w.Line($"writer.WriteUnionIndex({Int(index)});");
            Write(w, branch, $"value{n}_{Int(index)}", field, notNull: true);
            w.Line("break;");
            w.Outdent();
        }

        w.Line("default:");
        w.Indent();
        w.Line($"throw {Support}.UnionValueMismatch({expression}, {CSharpNames.Literal(field)});");
        w.Outdent();
        w.Close();
    }

    private void ReadArray(CodeWriter w, ArraySchema array, string target, bool reuse)
    {
        if (types.EntryOf(array) is { } entry)
        {
            ReadEntries(w, entry, target);
            return;
        }

        // Only a List<T> is reused; arrays of another type are read into a new list, then converted.
        var existing = reuse && types.CollectionOf(array) == CodeGenCollectionType.List ? target : "null";
        if (PrimitiveList(array.Items) is { } list)
        {
            w.Line($"{target} = {types.FromList(array, $"{Support}.Read{list}(ref reader, {existing})")};");
            return;
        }

        if (types.Serializer(array.Items) is { } codec)
        {
            w.Line($"{target} = {types.FromList(array, $"{Support}.ReadList<{types.TypeOf(array.Items)}, {codec}>(ref reader, {existing}, {Int(TypeMapper.MinimumSize(array.Items))}, depth + 1)")};");
            return;
        }

        var n = _next++;
        var itemType = types.TypeOf(array.Items);
        w.Open();
        w.Line($"var items{n} = new {TypeMapper.ListType}<{itemType}>();");
        w.Line($"int count{n};");
        w.Open($"while ((count{n} = {Support}.ReadBlockItemCount(ref reader, {Int(TypeMapper.MinimumSize(array.Items))}, items{n}.Count)) != 0)");
        w.Open($"if (items{n}.Count == 0)");
        w.Line($"items{n}.Capacity = {Support}.InitialCapacity(count{n});");
        w.Close();
        w.Open($"for (var i{n} = 0; i{n} < count{n}; i{n}++)");
        w.Line($"{itemType} item{n};");
        Read(w, array.Items, $"item{n}");
        w.Line($"items{n}.Add(item{n});");
        w.Close();
        w.Close();
        w.Line($"{target} = {types.FromList(array, $"items{n}")};");
        w.Close();
    }

    // The reverse of WriteEntries; the last entry of a key wins, as in a map.
    private void ReadEntries(CodeWriter w, RecordSchema entry, string target)
    {
        var minimumEntrySize = Int(TypeMapper.MinimumSize(entry));
        var (key, value) = (entry.Fields[0].Schema, entry.Fields[1].Schema);
        var (keyType, valueType) = (types.TypeOf(key), types.TypeOf(value));
        var n = _next++;
        w.Open();
        w.Line($"var count{n} = {Support}.ReadBlockItemCount(ref reader, {minimumEntrySize}, 0);");
        w.Line($"var map{n} = new {TypeMapper.DictionaryType}<{keyType}, {valueType}>({Support}.InitialCapacity(count{n}));");
        w.Open($"while (count{n} != 0)");
        w.Open($"for (var i{n} = 0; i{n} < count{n}; i{n}++)");
        w.Line($"{keyType} key{n};");
        Read(w, key, $"key{n}");
        w.Line($"{valueType} value{n};");
        Read(w, value, $"value{n}");
        w.Line($"map{n}[key{n}] = value{n};");
        w.Close();
        w.Line($"count{n} = {Support}.ReadBlockItemCount(ref reader, {minimumEntrySize}, map{n}.Count);");
        w.Close();
        w.Line($"{target} = map{n};");
        w.Close();
    }

    private void ReadMap(CodeWriter w, MapSchema map, string target, bool reuse)
    {
        // Each entry has at least a key length byte. The first block's count sizes the dictionary, as in the generic reader.
        var minimumEntrySize = (int)System.Math.Min(1L + TypeMapper.MinimumSize(map.Values), int.MaxValue);
        if (types.Serializer(map.Values) is { } codec)
        {
            w.Line($"{target} = {Support}.ReadMap<{types.TypeOf(map.Values)}, {codec}>(ref reader, {(reuse && types.CollectionOf(map) == CodeGenCollectionType.List ? target : "null")}, {Int(minimumEntrySize)}, depth + 1);");
            return;
        }

        var n = _next++;
        var valueType = types.TypeOf(map.Values);
        w.Open();
        w.Line($"var count{n} = {Support}.ReadBlockItemCount(ref reader, {Int(minimumEntrySize)}, 0);");
        w.Line($"var map{n} = new {TypeMapper.DictionaryType}<string, {valueType}>({Support}.InitialCapacity(count{n}), global::System.StringComparer.Ordinal);");
        w.Open($"while (count{n} != 0)");
        w.Open($"for (var i{n} = 0; i{n} < count{n}; i{n}++)");
        w.Line($"var key{n} = reader.ReadString();");
        w.Line($"{valueType} value{n};");
        Read(w, map.Values, $"value{n}");
        w.Line($"map{n}[key{n}] = value{n};");
        w.Close();
        w.Line($"count{n} = {Support}.ReadBlockItemCount(ref reader, {Int(minimumEntrySize)}, map{n}.Count);");
        w.Close();
        w.Line($"{target} = map{n};");
        w.Close();
    }

    private void ReadUnion(CodeWriter w, UnionSchema union, string target)
    {
        if (types.StructOf(union) is { } unionStruct)
        {
            ReadStructUnion(w, unionStruct, target);
            return;
        }

        if (types.NullableHelper(union) is { } helper)
        {
            var branch = union.Branches[helper.ValueIndex];
            w.Line(helper.Suffix.Length == 0
                ? $"{target} = {Support}.ReadNullable<{types.TypeOf(branch)}, {types.Serializer(branch)}>(ref reader, {Int(helper.ValueIndex)}, depth + 1);"
                : $"{target} = {Support}.ReadNullable{helper.Suffix}(ref reader, {Int(helper.ValueIndex)});");
            return;
        }

        var n = _next++;
        w.Line($"var index{n} = reader.ReadUnionIndex();");
        w.Open($"switch (index{n})");
        for (var i = 0; i < union.Branches.Count; i++)
        {
            w.Line($"case {Int(i)}:");
            w.Indent();
            Read(w, union.Branches[i], target);
            w.Line("break;");
            w.Outdent();
        }

        w.Line("default:");
        w.Indent();
        w.Line($"throw {Support}.InvalidUnionIndex(index{n}, {Int(union.Branches.Count)});");
        w.Outdent();
        w.Close();
    }

    private void ReadStructUnion(CodeWriter w, UnionStruct union, string target)
    {
        var n = _next++;
        w.Line($"var index{n} = reader.ReadUnionIndex();");
        w.Open($"switch (index{n})");
        if (union.NullIndex >= 0)
        {
            w.Line($"case {Int(union.NullIndex)}:");
            w.Indent();
            w.Line($"{target} = default({union.Type});");
            w.Line("break;");
            w.Outdent();
        }

        foreach (var each in union.Cases)
        {
            w.Line($"case {Int(each.Index)}:");
            w.Open();
            w.Line($"{each.Type} value{n}_{Int(each.Index)};");
            Read(w, union.Schema.Branches[each.Index], $"value{n}_{Int(each.Index)}");
            w.Line($"{target} = {union.Type}.From{each.Name}(value{n}_{Int(each.Index)});");
            w.Line("break;");
            w.Close();
        }

        w.Line("default:");
        w.Indent();
        w.Line($"throw {Support}.InvalidUnionIndex(index{n}, {Int(union.Schema.Branches.Count)});");
        w.Outdent();
        w.Close();
    }
}
