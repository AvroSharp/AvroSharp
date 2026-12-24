using System.Collections.Generic;
using System.Linq;
using AvroSharp.Generic;
using AvroSharp.Schemas;

namespace AvroSharp.CodeGen;

/// <summary>Maps schemas to C# types.</summary>
/// <remarks>
/// Logical types map as <see cref="CodeGenOptions.LogicalTypes"/> says (see <see cref="LogicalTypes"/>). A union of
/// <c>null</c> and one other type maps to that type made nullable; any other union with more than one type maps to
/// <c>object?</c>, or to a struct generated in its record (<see cref="CodeGenUnionType.Struct"/>), which
/// <see cref="RegisterUnions"/> names before the record's code is generated.
/// </remarks>
internal sealed class TypeMapper(CSharpNames names, CodeGenOptions options, bool declaredTypes = false, UnionRegistry? unions = null, IReadOnlyDictionary<UnionSchema, string>? declaredUnions = null, IReadOnlyDictionary<AvroSchema, CodeGenCollectionType>? declaredCollections = null, IReadOnlyCollection<AvroSchema>? declaredEntries = null, IReadOnlyList<DeclaredEnum>? declaredEnums = null, IReadOnlyCollection<string>? declaredStructs = null)
{
    private readonly UnionRegistry _registry = unions ?? new UnionRegistry();
    private Dictionary<UnionSchema, UnionStruct> Structs => _registry.Structs;

    /// <summary>
    /// Gets whether unions with more than one branch besides <c>null</c> become structs: with
    /// <see cref="CodeGenUnionType.Struct"/>, outside the Apache.Avro compatibility mode and the types of
    /// <c>[AvroSerializable]</c>, whose members have the types the user declared.
    /// </summary>
    public bool StructUnions => !declaredTypes && options.UnionTypes is CodeGenUnionType.Struct or CodeGenUnionType.Union && !options.ApacheCompatible;

    /// <summary>Gets whether those structs are C# 15 union types (<see cref="CodeGenUnionType.Union"/>).</summary>
    public bool LanguageUnions => StructUnions && options.UnionTypes == CodeGenUnionType.Union;

    /// <summary>
    /// Gets the C# type a declared type gives a union of records (a base class of its branches, #270), or
    /// <see langword="null"/>. Such a union is written by the value's runtime type, as an <c>object?</c> union is,
    /// also when it has one branch.
    /// </summary>
    public string? DeclaredUnionType(AvroSchema schema) =>
        schema is UnionSchema union && declaredUnions is not null && declaredUnions.TryGetValue(union, out var type) ? type : null;

    /// <summary>Gets the struct of a union, or <see langword="null"/> when it has none.</summary>
    public UnionStruct? StructOf(AvroSchema schema) => schema is UnionSchema union && Structs.TryGetValue(union, out var found) ? found : null;

    /// <summary>
    /// Names the structs of a record's unions (<see cref="StructUnions"/>): <c>{Property}Union</c>, with <c>Item</c>
    /// and <c>Value</c> for arrays and maps, and a case's name for a union in another's branch. Returns them in the
    /// order to generate them.
    /// </summary>
    public IReadOnlyList<UnionStruct> RegisterUnions(RecordSchema record, string recordType, string recordName, IReadOnlyList<string> properties)
    {
        if (_registry.ByRecord.TryGetValue(record, out var registered))
        {
            return registered;
        }

        var result = new List<UnionStruct>();
        _registry.ByRecord[record] = result;
        if (!StructUnions)
        {
            return result;
        }

        var taken = new HashSet<string>(properties, System.StringComparer.Ordinal) { recordName };
        for (var i = 0; i < record.Fields.Count; i++)
        {
            var field = record.Fields[i];
            RegisterUnionsIn(field.Schema, CSharpNames.Pascal(field.Name), record.FullName + "." + field.Name, recordType, taken, result);
        }

        return result;
    }

    private void RegisterUnionsIn(AvroSchema schema, string prefix, string where, string recordType, HashSet<string> taken, List<UnionStruct> result)
    {
        if (Logical(schema) is not null)
        {
            return;
        }

        switch (schema)
        {
            case ArraySchema array:
                RegisterUnionsIn(array.Items, prefix + "Item", where + " items", recordType, taken, result);
                break;
            case MapSchema map:
                RegisterUnionsIn(map.Values, prefix + "Value", where + " values", recordType, taken, result);
                break;
            case UnionSchema union when Structs.ContainsKey(union):
                break;
            case UnionSchema union:
                var (nullIndex, others) = Classify(union);
                if (others.Count < 2)
                {
                    foreach (var index in others)
                    {
                        RegisterUnionsIn(union.Branches[index], prefix, where, recordType, taken, result);
                    }

                    break;
                }

                // A union in a branch is named, and its type known, before this one's cases need its type.
                var caseNames = CaseNames(union, others);
                for (var i = 0; i < others.Count; i++)
                {
                    RegisterUnionsIn(union.Branches[others[i]], prefix + caseNames[i], where + " " + caseNames[i], recordType, taken, result);
                }

                var name = Unique(taken, prefix + "Union");

                var cases = others.Select((index, i) =>
                {
                    var branch = union.Branches[index];
                    var type = TypeOf(branch);
                    var isInterface = type.StartsWith("global::System.Collections.Generic.IReadOnlyList<", System.StringComparison.Ordinal);
                    return new UnionCase(index, caseNames[i], type, IsValueType(branch), !isInterface && !LogicalTypes.IsConverted(branch, options));
                }).ToList();
                var found = new UnionStruct(name, recordType + "." + name, union, where, nullIndex, cases);
                Structs[union] = found;
                result.Add(found);
                break;
        }
    }

    // A case's name: a named type's C# name, a logical type's name, or the Avro type's. Names two branches share get
    // the named types' full names, then an index.
    private List<string> CaseNames(UnionSchema union, List<int> others)
    {
        var result = others.Select(index => CaseName(union.Branches[index], full: false)).ToList();
        // Match and Switch take a parameter per case, named after it in camelCase, so case alone doesn't tell names apart.
        var shared = result.GroupBy(name => name, System.StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(System.StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < result.Count; i++)
        {
            if (shared.Contains(result[i]))
            {
                result[i] = CaseName(union.Branches[others[i]], full: true);
            }

            // IsNull is the null branch's.
            if (string.Equals(result[i], "Null", System.StringComparison.OrdinalIgnoreCase))
            {
                result[i] = "Null_";
            }
        }

        var seen = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < result.Count; i++)
        {
            result[i] = Unique(seen, result[i]);
        }

        return result;
    }

    // The name, with as many underscores after it as it takes to be one the set doesn't have yet; added to the set.
    private static string Unique(HashSet<string> taken, string name)
    {
        var underscores = 0;
        while (taken.Contains(underscores == 0 ? name : name + new string('_', underscores)))
        {
            underscores++;
        }

        var unique = underscores == 0 ? name : name + new string('_', underscores);
        taken.Add(unique);
        return unique;
    }

    private string CaseName(AvroSchema branch, bool full)
    {
        if (LogicalTypes.LogicalTypeName(branch) is { } logical && Logical(branch) is not null)
        {
            return Identifier(logical);
        }

        return branch switch
        {
            NamedSchema named when full => Identifier(names.TypeName(named).ReplaceOrdinal("global::", string.Empty)),
            NamedSchema named => names.SimpleName(named).TrimStart('@'),
            ArraySchema => "Array",
            MapSchema => "Map",
            _ => CSharpNames.Pascal(branch.Type.ToString()),
        };
    }

    // A name as a PascalCase identifier part: letters, digits and underscores, other characters separating words.
    private static string Identifier(string name)
    {
        var words = new string(name.Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '_').ToArray());
        return CSharpNames.Pascal(words);
    }


    public const string ListType = "global::System.Collections.Generic.List";
    public const string DictionaryType = "global::System.Collections.Generic.Dictionary";

    /// <summary>Makes a reference type nullable: <c>T?</c> with nullable annotations (C# 8 and later), otherwise <c>T</c>.</summary>
    public string Nullable(string referenceType) => options.NullableAnnotations ? referenceType + "?" : referenceType;

    /// <summary>Gets how record fields become property names: the option, or the mode's default (avrogen's names for Apache).</summary>
    public PropertyNaming Naming => options.PropertyNames ?? (options.ApacheCompatible ? PropertyNaming.Avro : PropertyNaming.PascalCase);

    /// <summary>
    /// Gets whether the generated code may use C# 11 for .NET 8 and later (behind <c>#if NET8_0_OR_GREATER</c>): UTF-8
    /// literals and static abstract interface members.
    /// </summary>
    public bool Modern => options.LanguageVersion >= 11;

    /// <summary>Gets the major C# version the generated code may use.</summary>
    public int LanguageVersion => options.LanguageVersion;

    /// <summary>Gets whether arrays and maps are written with their sizes (<see cref="CodeGenOptions.WriteBlockSizes"/>).</summary>
    public bool WriteBlockSizes => options.WriteBlockSizes;

    /// <summary>Gets whether a field is a <c>required</c> member (<see cref="CodeGenOptions.RequiredMembers"/>): it has no schema default.</summary>
    public bool IsRequired(RecordField field) => options.RequiredMembers && options.LanguageVersion >= 11 && !field.HasDefaultValue;

    /// <summary>
    /// Gets the C# type of an array or a map: what the declared member has (#305), or
    /// <see cref="CodeGenOptions.CollectionType"/> for arrays and a dictionary for maps.
    /// </summary>
    public CodeGenCollectionType CollectionOf(AvroSchema schema) =>
        declaredCollections is not null && declaredCollections.TryGetValue(schema, out var declared) ? declared
        : schema is ArraySchema ? options.CollectionType : CodeGenCollectionType.List;

    /// <summary>Gets the key and value record of an array that a declared member holds as a dictionary (#308), or <see langword="null"/>.</summary>
    public RecordSchema? EntryOf(AvroSchema schema) =>
        declaredEntries is not null && declaredEntries.Any(entries => ReferenceEquals(entries, schema)) ? (RecordSchema)((ArraySchema)schema).Items : null;

    /// <summary>Gets the members of a declared enum that is written by name (#305), or <see langword="null"/> when its values are the symbols' positions.</summary>
    public IReadOnlyList<DeclaredEnumMember>? EnumMembers(EnumSchema schema) =>
        declaredEnums?.FirstOrDefault(declared => string.Equals(declared.AvroFullName, schema.FullName, System.StringComparison.Ordinal))?.Members;

    /// <summary>Gets whether a record is a struct the user declared (#305).</summary>
    public bool IsStruct(AvroSchema schema) =>
        declaredStructs is { Count: > 0 } && schema is RecordSchema record && declaredStructs.Contains(record.FullName, System.StringComparer.Ordinal);

    /// <summary>The array a reader built, as the property's type: a <c>T[]</c> copies it.</summary>
    public string FromList(ArraySchema array, string list) => CollectionOf(array) == CodeGenCollectionType.Array ? list + ".ToArray()" : list;

    /// <summary>Gets the accessibility keyword of generated types (<see cref="CodeGenOptions.Accessibility"/>).</summary>
    public string Accessibility => options.Accessibility == CodeGenAccessibility.Internal ? "internal" : "public";

    /// <summary>Gets the modifiers of a generated record or fixed type: its accessibility, and <c>sealed</c> unless <see cref="CodeGenOptions.SealedTypes"/> is off.</summary>
    public string ClassModifiers => options.SealedTypes ? Accessibility + " sealed" : Accessibility;

    /// <summary>Gets whether records become C# record classes (<see cref="CodeGenOptions.TypeKind"/>).</summary>
    public bool RecordTypes => options.TypeKind == CodeGenTypeKind.Record;

    /// <summary>
    /// Gets the struct codec type for values of <paramref name="schema"/>, used by the collection and union helpers,
    /// or <see langword="null"/> when there is none (logical types, enums, fixed, collections and unions stay inline).
    /// </summary>
    public string? Serializer(AvroSchema schema) => schema switch
    {
        _ when Logical(schema) is not null => null,
        RecordSchema record => names.SerializerHost(record) + ".ValueSerializer",
        PrimitiveSchema => schema.Type switch
        {
            AvroSchemaType.Boolean => Support + "AvroBooleanSerializer",
            AvroSchemaType.Int => Support + "AvroIntSerializer",
            AvroSchemaType.Long => Support + "AvroLongSerializer",
            AvroSchemaType.Float => Support + "AvroFloatSerializer",
            AvroSchemaType.Double => Support + "AvroDoubleSerializer",
            AvroSchemaType.String => Support + "AvroStringSerializer",
            AvroSchemaType.Bytes => Support + "AvroBytesSerializer",
            _ => null,
        },
        _ => null,
    };

    /// <summary>
    /// For a union of <c>null</c> and one type that a helper reads and writes, the helper's name suffix
    /// (<c>Int</c> for <c>ReadNullableInt</c>, or empty for the generic record helper) and the value's branch index;
    /// otherwise <see langword="null"/>.
    /// </summary>
    public (string Suffix, int ValueIndex)? NullableHelper(UnionSchema union)
    {
        var (nullIndex, others) = Classify(union);
        if (nullIndex < 0 || others.Count != 1 || union.Branches.Count != 2 || DeclaredUnionType(union) is not null)
        {
            return null;
        }

        var branch = union.Branches[others[0]];
        if (Logical(branch) is not null)
        {
            return null;
        }

        string? suffix = branch switch
        {
            RecordSchema => IsStruct(branch) ? null : string.Empty,
            PrimitiveSchema => branch.Type switch
            {
                AvroSchemaType.Boolean => "Boolean",
                AvroSchemaType.Int => "Int",
                AvroSchemaType.Long => "Long",
                AvroSchemaType.Float => "Float",
                AvroSchemaType.Double => "Double",
                AvroSchemaType.String => "String",
                AvroSchemaType.Bytes => "Bytes",
                _ => null,
            },
            _ => null,
        };
        return suffix is null ? null : (suffix, others[0]);
    }

    private const string Support = "global::AvroSharp.Serialization.Generated.";

    /// <summary>
    /// Gets a field's schema default as a C# expression for the constructor, or <see langword="null"/> when there is
    /// none or it cannot be written as one (logical types, records, fixed values, and unions whose default is null).
    /// A union's default is for the first branch it is a value of, as Avro 1.12 says.
    /// </summary>
    public string? DefaultValue(RecordField field)
    {
        if (field.DefaultValue is not { } json)
        {
            return null;
        }

        var branch = DefaultBranch(field.Schema, json);
        var literal = Literal(branch, json);
        if (literal is null || StructOf(field.Schema) is not { } union)
        {
            return literal;
        }

        // A union struct's default: the value of its branch.
        return union.Cases.FirstOrDefault(each => ReferenceEquals(union.Schema.Branches[each.Index], branch)) is { } found
            ? $"{union.Type}.From{found.Name}({literal})"
            : null;
    }

    // The schema a default is a value of: for a union, its first branch that accepts it, as the readers pick it
    // (GenericDatumJsonReader), not always the first branch.
    private static AvroSchema DefaultBranch(AvroSchema schema, System.Text.Json.JsonElement json)
    {
        if (schema is not UnionSchema union)
        {
            return schema;
        }

        foreach (var branch in union.Branches)
        {
            try
            {
                GenericDatumJsonReader.ReadDefault(branch, json);
                return branch;
            }
            catch (System.Exception ex) when (ex is AvroException or System.InvalidOperationException or System.FormatException)
            {
                // Not a value of this branch.
            }
        }

        return union.Branches[0];
    }

    /// <summary>
    /// Gets the Avro encoding of a field's default when it has no C# literal (<see cref="DefaultValue"/> is
    /// <see langword="null"/>): records, fixed values, logical types, and collections and unions of them. The
    /// constructor decodes it with the field's reader, so it gets the value a reader gives the field when the data
    /// lacks it (#131). <see langword="null"/> when there is no default, or it is <c>null</c>.
    /// </summary>
    public byte[]? DefaultBytes(RecordField field)
    {
        if (field.DefaultValue is not { } json || DefaultValue(field) is not null)
        {
            return null;
        }

        if (DefaultBranch(field.Schema, json).Type == AvroSchemaType.Null)
        {
            return null;
        }

        CheckDecimals(field, field.Schema, json);
        return GenericDatumWriter.Create(field.Schema).WriteToArray(GenericDatumJsonReader.ReadDefault(field.Schema, json));
    }

    // A decimal in a default that System.Decimal or the precision cannot hold is valid in the schema, but the
    // constructor, or writing the value, would throw (#141): it is an error here instead.
    private void CheckDecimals(RecordField field, AvroSchema schema, System.Text.Json.JsonElement json)
    {
        if (Logical(schema) is { Type: "decimal" } && schema.LogicalType is DecimalLogicalType dec)
        {
            var data = GenericDatumWriter.Create(schema).WriteToArray(GenericDatumJsonReader.ReadDefault(schema, json));
            try
            {
                var reader = new AvroSharp.IO.AvroReader(data);
                var scratch = new byte[data.Length + 16];
                var writer = new AvroSharp.IO.AvroWriter(scratch);
                if (schema is FixedSchema fixedSchema)
                {
                    AvroSharp.Serialization.AvroLogicalValues.WriteDecimalFixed(ref writer, AvroSharp.Serialization.AvroLogicalValues.ReadDecimalFixed(ref reader, dec.Scale, fixedSchema.Size), dec.Scale, dec.Precision, fixedSchema.Size);
                }
                else
                {
                    AvroSharp.Serialization.AvroLogicalValues.WriteDecimalBytes(ref writer, AvroSharp.Serialization.AvroLogicalValues.ReadDecimalBytes(ref reader, dec.Scale), dec.Scale, dec.Precision);
                }
            }
            catch (AvroException ex)
            {
                throw new System.InvalidOperationException($"The default of field '{field.Name}' has a decimal that the generated C# decimal cannot hold: {ex.Message}", ex);
            }

            return;
        }

        switch (schema)
        {
            case UnionSchema union:
                CheckDecimals(field, DefaultBranch(union, json), json);
                break;
            case ArraySchema array when json.ValueKind == System.Text.Json.JsonValueKind.Array:
                foreach (var item in json.EnumerateArray())
                {
                    CheckDecimals(field, array.Items, item);
                }

                break;
            case MapSchema map when json.ValueKind == System.Text.Json.JsonValueKind.Object:
                foreach (var entry in json.EnumerateObject())
                {
                    CheckDecimals(field, map.Values, entry.Value);
                }

                break;
            case RecordSchema record when json.ValueKind == System.Text.Json.JsonValueKind.Object:
                foreach (var inner in record.Fields)
                {
                    if (json.TryGetProperty(inner.Name, out var value))
                    {
                        CheckDecimals(field, inner.Schema, value);
                    }
                    else if (inner.DefaultValue is { } innerDefault)
                    {
                        CheckDecimals(field, inner.Schema, innerDefault);
                    }
                }

                break;
        }
    }

    private string? Literal(AvroSchema schema, System.Text.Json.JsonElement json)
    {
        if (Logical(schema) is not null)
        {
            return null;
        }

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        switch (schema)
        {
            case EnumSchema enumSchema when json.ValueKind == System.Text.Json.JsonValueKind.String:
                return names.TypeName(enumSchema) + "." + CSharpNames.Identifier(json.GetString()!);
            case ArraySchema array when json.ValueKind == System.Text.Json.JsonValueKind.Array:
                {
                    var items = json.EnumerateArray().Select(item => Literal(array.Items, item)).ToList();
                    return items.Any(item => item is null) ? null : ArrayLiteral(array, items);
                }

            case MapSchema map when json.ValueKind == System.Text.Json.JsonValueKind.Object:
                {
                    var entries = json.EnumerateObject().Select(entry => (entry.Name, Value: Literal(map.Values, entry.Value))).ToList();
                    return entries.Any(entry => entry.Value is null)
                        ? null
                        : entries.Count == 0
                            ? $"new {TypeOf(schema)}()"
                            : $"new {TypeOf(schema)} {{ {string.Join(", ", entries.Select(entry => $"[{CSharpNames.Literal(entry.Name)}] = {entry.Value}"))} }}";
                }

            case PrimitiveSchema:
                return schema.Type switch
                {
                    AvroSchemaType.Boolean when json.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => json.GetBoolean() ? "true" : "false",
                    AvroSchemaType.Int when json.ValueKind == System.Text.Json.JsonValueKind.Number && json.TryGetInt32(out var i) => i == int.MinValue ? "int.MinValue" : i.ToString(invariant),
                    AvroSchemaType.Long when json.ValueKind == System.Text.Json.JsonValueKind.Number && json.TryGetInt64(out var l) => l == long.MinValue ? "long.MinValue" : l.ToString(invariant) + "L",
                    AvroSchemaType.Float => Floating(json, "float", "f"),
                    AvroSchemaType.Double => Floating(json, "double", "d"),
                    AvroSchemaType.String when json.ValueKind == System.Text.Json.JsonValueKind.String => CSharpNames.Literal(json.GetString()!),
                    AvroSchemaType.Bytes when json.ValueKind == System.Text.Json.JsonValueKind.String => Bytes(json.GetString()!),
                    _ => null,
                };
            default:
                return null;
        }
    }

    // A floating-point default: a JSON number, or NaN/Infinity/-Infinity as a string (as Java writes them).
    private static string? Floating(System.Text.Json.JsonElement json, string type, string suffix)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (json.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            return json.GetString() switch
            {
                "NaN" => type + ".NaN",
                "Infinity" => type + ".PositiveInfinity",
                "-Infinity" => type + ".NegativeInfinity",
                _ => null,
            };
        }

        if (json.ValueKind != System.Text.Json.JsonValueKind.Number || !json.TryGetDouble(out var value))
        {
            return null;
        }

        // A number beyond the type's range reads as an infinity, and has no literal of its own (#131).
        var isFloat = string.Equals(suffix, "f", System.StringComparison.Ordinal);
        var rounded = isFloat ? (float)value : value;
        if (double.IsInfinity(rounded))
        {
            return type + (rounded > 0 ? ".PositiveInfinity" : ".NegativeInfinity");
        }

        var text = isFloat ? ((float)value).ToString("R", invariant) : value.ToString("R", invariant);
        return text.Contains('E', System.StringComparison.Ordinal) || text.Contains('.', System.StringComparison.Ordinal) ? text + suffix : text + ".0" + suffix;
    }

    // A bytes default is a JSON string whose characters are the bytes (code points 0 to 255).
    private static string? Bytes(string text)
    {
        if (text.Any(c => c > 0xFF))
        {
            return null;
        }

        return text.Length == 0
            ? "global::System.Array.Empty<byte>()"
            : "new byte[] { " + string.Join(", ", text.Select(c => ((int)c).ToString(System.Globalization.CultureInfo.InvariantCulture))) + " }";
    }

    /// <summary>Gets whether nullable reference type annotations are emitted (C# 8 and later).</summary>
    public bool Annotations => options.NullableAnnotations;

    /// <summary>Gets the null-forgiving operator when annotations are on, otherwise nothing.</summary>
    public string NullForgiving => options.NullableAnnotations ? "!" : string.Empty;

    /// <summary>Gets the logical-type mapping of <paramref name="schema"/>, or <see langword="null"/> when it keeps its underlying type.</summary>
    public LogicalValue? Logical(AvroSchema schema) => LogicalTypes.For(schema, options);

    /// <summary>Gets the C# type of a value of <paramref name="schema"/>.</summary>
    public string TypeOf(AvroSchema schema) => Logical(schema)?.Type ?? UnderlyingType(schema);

    /// <summary>Gets whether values of <paramref name="schema"/> are C# value types.</summary>
    public bool IsValueType(AvroSchema schema) =>
        Logical(schema) is { } logical ? logical.IsValueType
        : schema is EnumSchema || StructOf(schema) is not null || IsStruct(schema)
        || schema.Type is AvroSchemaType.Boolean or AvroSchemaType.Int or AvroSchemaType.Long or AvroSchemaType.Float or AvroSchemaType.Double;

    /// <summary>
    /// Gets the initializer that keeps a non-nullable property valid before it is set, or <see langword="null"/>
    /// when the type's default value is already valid. Built-in logical-type mappings are value types; a converter's
    /// reference type starts as <c>null!</c>, like a record, until the constructor or a reader sets it.
    /// </summary>
    public string? Initializer(AvroSchema schema) => Logical(schema) is { } logical
        ? (logical.IsValueType ? null : "null" + NullForgiving)
        : schema switch
    {
        ArraySchema array => ArrayLiteral(array, []),
        MapSchema => $"new {TypeOf(schema)}()",
        RecordSchema or FixedSchema => "null" + NullForgiving,
        UnionSchema union when Classify(union) is { NullIndex: < 0, Others.Count: 1 } single => Initializer(union.Branches[single.Others[0]]),
        _ => schema.Type switch
        {
            AvroSchemaType.Bytes => "global::System.Array.Empty<byte>()",
            AvroSchemaType.String => "\"\"",
            _ => null,
        },
    };

    // An array of these items, as the property's type takes it: a list, or a C# array (empty: Array.Empty).
    private string ArrayLiteral(ArraySchema array, List<string?> items)
    {
        var itemType = TypeOf(array.Items);
        return (options.CollectionType, items.Count) switch
        {
            (CodeGenCollectionType.List, 0) => $"new {ListType}<{itemType}>()",
            (CodeGenCollectionType.List or CodeGenCollectionType.ReadOnlyList, _) => $"new {ListType}<{itemType}> {{ {string.Join(", ", items)} }}",
            (_, 0) => $"global::System.Array.Empty<{itemType}>()",
            _ => $"new {itemType}[] {{ {string.Join(", ", items)} }}",
        };
    }

    private string DictionaryOf(AvroSchema schema) =>
        CollectionOf(schema) == CodeGenCollectionType.ReadOnlyList ? "global::System.Collections.Generic.IReadOnlyDictionary" : DictionaryType;

    private string UnderlyingType(AvroSchema schema) => schema switch
    {
        NamedSchema named => names.TypeName(named),
        ArraySchema when EntryOf(schema) is { } entry => $"{DictionaryOf(schema)}<{TypeOf(entry.Fields[0].Schema)}, {TypeOf(entry.Fields[1].Schema)}>",
        ArraySchema array => CollectionOf(array) switch
        {
            CodeGenCollectionType.Array => TypeOf(array.Items) + "[]",
            CodeGenCollectionType.ReadOnlyList => $"global::System.Collections.Generic.IReadOnlyList<{TypeOf(array.Items)}>",
            _ => $"{ListType}<{TypeOf(array.Items)}>",
        },
        MapSchema map => $"{DictionaryOf(map)}<string, {TypeOf(map.Values)}>",
        UnionSchema union => UnionType(union),
        _ => schema.Type switch
        {
            AvroSchemaType.Null => Nullable("object"),
            AvroSchemaType.Boolean => "bool",
            AvroSchemaType.Int => "int",
            AvroSchemaType.Long => "long",
            AvroSchemaType.Float => "float",
            AvroSchemaType.Double => "double",
            AvroSchemaType.Bytes => "byte[]",
            _ => "string",
        },
    };

    /// <summary>Classifies a union: its null branch (or -1) and its other branches.</summary>
    public static (int NullIndex, List<int> Others) Classify(UnionSchema union)
    {
        var nullIndex = -1;
        var others = new List<int>();
        for (var i = 0; i < union.Branches.Count; i++)
        {
            if (union.Branches[i].Type == AvroSchemaType.Null)
            {
                nullIndex = i;
            }
            else
            {
                others.Add(i);
            }
        }

        return (nullIndex, others);
    }

    /// <summary>
    /// Gets the smallest number of bytes a value can occupy, used to bound block counts before allocating. A record
    /// that is still being measured (recursion) counts as 0, so the result is a safe lower bound.
    /// </summary>
    public static int MinimumSize(AvroSchema schema) => MinimumSize(schema, []);

    private static int MinimumSize(AvroSchema schema, HashSet<RecordSchema> open) => schema switch
    {
        RecordSchema record => open.Add(record) ? MeasureRecord(record, open) : 0,
        FixedSchema fixedSchema => fixedSchema.Size,
        _ => schema.Type switch
        {
            AvroSchemaType.Null => 0,
            AvroSchemaType.Float => sizeof(float),
            AvroSchemaType.Double => sizeof(double),
            _ => 1,
        },
    };

    private static int MeasureRecord(RecordSchema record, HashSet<RecordSchema> open)
    {
        var size = record.Fields.Sum(f => (long)MinimumSize(f.Schema, open));
        open.Remove(record);
        return (int)System.Math.Min(size, int.MaxValue);
    }

    private string UnionType(UnionSchema union)
    {
        var (nullIndex, others) = Classify(union);
        if (DeclaredUnionType(union) is { } declared)
        {
            return nullIndex < 0 ? declared : Nullable(declared);
        }

        if (others.Count == 1)
        {
            var branch = union.Branches[others[0]];
            var type = TypeOf(branch);
            if (nullIndex < 0)
            {
                return type;
            }

            // Nullable<T> for value types exists in every C# version; reference types need annotations (C# 8).
            return IsValueType(branch) ? type + "?" : Nullable(type);
        }

        // An object? union is written by switching on the value's runtime type, so two branches with the same C# type
        // (a string and a fixed uuid are both Guid) can be neither told apart nor compiled (CS8120).
        var seen = new Dictionary<string, AvroSchema>(System.StringComparer.Ordinal);
        foreach (var branch in others.Select(index => union.Branches[index]))
        {
            var type = TypeOf(branch);
            if (seen.TryGetValue(type, out var earlier))
            {
                throw new AvroException(
                    $"The union branches {Describe(earlier)} and {Describe(branch)} both map to the C# type {type}, so generated code " +
                    "cannot tell them apart. Change the schema, or map logical types to their underlying types " +
                    "(AvroSharpLogicalTypes=raw, not available with AvroSharpApacheCompatible).");
            }

            seen.Add(type, branch);
        }

        // The record's options decide, whoever asks: a union struct is registered when its record is.
        return Structs.TryGetValue(union, out var found) ? found.Type : Nullable("object");
    }

    // A named type by its full name, anything else as its JSON (for example {"type":"string","logicalType":"uuid"}).
    private static string Describe(AvroSchema schema) => schema switch
    {
        NamedSchema named when schema.LogicalType is { } logical => $"'{named.FullName}' ({logical.Name})",
        NamedSchema named => $"'{named.FullName}'",
        _ => schema.ToString(),
    };
}
