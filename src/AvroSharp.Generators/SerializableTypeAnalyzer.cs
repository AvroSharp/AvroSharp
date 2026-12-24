using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Xml.Linq;
using AvroSharp.CodeGen;
using AvroSharp.Schemas;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AvroSharp.Generators;

/// <summary>
/// Builds the schema of an <c>[AvroSerializable]</c> type from its members (docs/design.md §6.5), with every record
/// and enum it uses, checks each member against the C# type its field is read as, and generates the serializers.
/// </summary>
internal sealed class SerializableTypeAnalyzer
{
    public const string AttributeName = Attributes + "AvroSerializableAttribute";

    private const string Attributes = "AvroSharp.Serialization.";
    private const string NameAttribute = Attributes + "AvroNameAttribute";
    private const string AliasAttribute = Attributes + "AvroAliasAttribute";
    private const string DocAttribute = Attributes + "AvroDocAttribute";
    private const string IgnoreAttribute = Attributes + "AvroIgnoreAttribute";
    private const string DefaultAttribute = Attributes + "AvroDefaultAttribute";
    private const string DecimalAttribute = Attributes + "AvroDecimalAttribute";
    private const string FixedAttribute = Attributes + "AvroFixedAttribute";
    private const string LogicalTypeAttribute = Attributes + "AvroLogicalTypeAttribute";
    private const string UnionAttribute = Attributes + "AvroUnionAttribute";
    private const string EnumDefaultAttribute = Attributes + "AvroEnumDefaultAttribute";
    private const string FieldPositionAttribute = Attributes + "AvroFieldPositionAttribute";
    private const string DefaultsAttribute = Attributes + "AvroSerializableDefaultsAttribute";
    private const string ConverterAttribute = Attributes + "AvroConverterAttribute";
    private const string DerivedTypeAttribute = Attributes + "AvroDerivedTypeAttribute";
    private const string FlattenAttribute = Attributes + "AvroFlattenAttribute";
    private const string EntriesAttribute = Attributes + "AvroEntriesAttribute";

    // The attributes that say how a member's value is written, which a flattened member has none of.
    private static readonly string[] s_valueAttributes =
    [
        NameAttribute, AliasAttribute, DocAttribute, DefaultAttribute, DecimalAttribute, FixedAttribute, LogicalTypeAttribute, UnionAttribute, ConverterAttribute, EntriesAttribute,
    ];

    private const int CamelCase = 1;

    private static readonly SymbolDisplayFormat s_typeFormat = SymbolDisplayFormat.FullyQualifiedFormat;

    private static readonly SymbolDisplayFormat s_annotatedTypeFormat = s_typeFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private readonly Compilation _compilation;
    private readonly CancellationToken _cancellationToken;
    private readonly List<DiagnosticInfo> _diagnostics;
    private readonly int _assemblyNaming;

    // Every named type written so far, by Avro full name: a later use refers to it by name, and another C# type of the
    // same name is a collision.
    private readonly Dictionary<string, ISymbol> _defined = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _fixedSizes = new(StringComparer.Ordinal);
    private readonly List<RecordInfo> _records = [];
    private readonly List<DeclaredEnum> _enums = [];
    private readonly List<string> _byteArrayFixed = [];

    // The converters the schema names with "avrosharp.converter", for CodeGen, by name.
    private readonly Dictionary<string, CodeGenConverter> _converters = new(StringComparer.Ordinal);
    private Dictionary<ITypeSymbol, List<TypeConverter>>? _assemblyConverters;

    // The [AvroConverter] of the member being written, and whether a value used it; and whether a converter's TAvro is
    // being written, which no converter applies to.
    private TypeConverter? _memberConverter;
    private bool _memberConverterUsed;
    private bool _converting;

    private SerializableTypeAnalyzer(Compilation compilation, List<DiagnosticInfo> diagnostics, CancellationToken cancellationToken)
    {
        _compilation = compilation;
        _diagnostics = diagnostics;
        _cancellationToken = cancellationToken;
        _assemblyNaming = compilation.Assembly.GetAttributes()
            .Where(a => Is(a, DefaultsAttribute))
            .Select(a => Named<int?>(a, "FieldNames") ?? 0)
            .FirstOrDefault();
    }

    private Utf8JsonWriter Json { get; set; } = null!;

    /// <summary>Analyzes <paramref name="type"/> and generates its serializers, or reports why it can't.</summary>
    public static SerializableTypeModel Analyze(INamedTypeSymbol type, Compilation compilation, LanguageVersion languageVersion, CancellationToken cancellationToken)
    {
        // Not every character of a type's name may be in a hint name: generic brackets, or a keyword's '@'.
        var hintName = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat).Replace('<', '_').Replace('>', '_').Replace('@', '_') + ".Avro.g.cs";
        var diagnostics = new List<DiagnosticInfo>();
        var analyzer = new SerializableTypeAnalyzer(compilation, diagnostics, cancellationToken);
        var source = analyzer.Run(type, MajorVersion(languageVersion));
        return new SerializableTypeModel(hintName, diagnostics.Any(IsError) ? null : source, new EquatableArray<DiagnosticInfo>(diagnostics));
    }

    private static bool IsError(DiagnosticInfo diagnostic) => !SerializableTypeDiagnostics.IsWarning(diagnostic.Id);

    private static int MajorVersion(LanguageVersion version) => version < LanguageVersion.CSharp7_2 ? 0 : (int)version / 100;

    private string? Run(INamedTypeSymbol type, int languageVersion)
    {
        if (!CheckDeclaredType(type, _diagnostics))
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            Json = json;
            WriteRecord(type);
        }

        if (_diagnostics.Any(IsError))
        {
            return null;
        }

        var schemaJson = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        return Generate(type, schemaJson, languageVersion);
    }

    private string? Generate(INamedTypeSymbol type, string schemaJson, int languageVersion)
    {
        RecordSchema schema;
        try
        {
            schema = (RecordSchema)AvroSchema.Parse(schemaJson);
        }
        catch (AvroSchemaException ex)
        {
            Report(SerializableTypeDiagnostics.InvalidDefault, $"The schema of {type.Name} is not valid: {ex.Message}", type);
            return null;
        }

        var records = new Dictionary<string, RecordSchema>(StringComparer.Ordinal);
        Collect(schema, records);
        var declared = _records.Select(r => new DeclaredRecord(records[r.FullName], Namespace(r.Type), QualifiedName(r.Type), r.Type.IsRecord, r.Paths, r.Type.InstanceConstructors.Any(c => !c.IsImplicitlyDeclared), r.Flattened, Creation(r.Type), HasRequiredMembers(r.Type), Containers(r.Type), r.Type.TypeKind == TypeKind.Struct)).ToList();
        var unionTypes = new Dictionary<UnionSchema, string>(new ReferenceComparer<UnionSchema>());
        var collections = new Dictionary<AvroSchema, CodeGenCollectionType>(new ReferenceComparer<AvroSchema>());
        var entries = new List<AvroSchema>();
        var memberTypes = new DeclaredMemberTypes(unionTypes, collections, entries);
        for (var i = 0; i < declared.Count; i++)
        {
            for (var j = 0; j < _records[i].Members.Count; j++)
            {
                var member = _records[i].Members[j];
                MapMemberTypes(MemberType(member), declared[i].Schema.Fields[j].Schema, Attribute(member, UnionAttribute) is not null, unionTypes, collections, entries);
            }
        }

        var options = new CodeGenOptions
        {
            LanguageVersion = languageVersion,
            NullableAnnotations = languageVersion >= 8,
            TargetHasDateOnly = _compilation.GetTypeByMetadataName("System.DateOnly") is not null,
            ByteArrayFixed = _byteArrayFixed,
            Converters = _converters.Count == 0 ? null : [.. _converters.Values],
            NarrowIntegers = true,
        };

        if (!CheckMemberTypes(declared, options, memberTypes))
        {
            return null;
        }

        try
        {
            return CSharpCodeGenerator.GenerateDeclared([declared[0]], declared, _enums, options, memberTypes)[0].Text;
        }
        catch (Exception ex) when (ex is AvroException or ArgumentException or InvalidOperationException)
        {
            Report(SerializableTypeDiagnostics.GenerationFailed, ex.Message, type);
            return null;
        }
    }

    // A member must be of the type its field is read as. The mapping is built to agree, so a mismatch is a type this
    // version can't map (TimeSpan on .NET 8, or a logical type on a raw number).
    private bool CheckMemberTypes(List<DeclaredRecord> declared, CodeGenOptions options, DeclaredMemberTypes memberTypes)
    {
        var plain = new CodeGenOptions
        {
            LanguageVersion = options.LanguageVersion,
            NullableAnnotations = false,
            TargetHasDateOnly = options.TargetHasDateOnly,
            ByteArrayFixed = options.ByteArrayFixed,
            Converters = options.Converters,
            NarrowIntegers = options.NarrowIntegers,
        };

        var ok = true;
        for (var i = 0; i < declared.Count; i++)
        {
            var expected = CSharpCodeGenerator.DeclaredFieldTypes(declared[i], declared, _enums, plain, memberTypes);
            var members = _records[i].Members;
            for (var j = 0; j < members.Count; j++)
            {
                var actual = MemberType(members[j]).ToDisplayString(s_typeFormat);
                if (!string.Equals(actual, expected[j], StringComparison.Ordinal))
                {
                    Report(
                        SerializableTypeDiagnostics.UnsupportedType,
                        $"{members[j].Name} is a {actual}, but its Avro field {CSharpNames.Literal(declared[i].Schema.Fields[j].Schema.CanonicalForm)} is read as {expected[j]}: make it that type, or change the field with an attribute.",
                        members[j]);
                    ok = false;
                }
            }
        }

        return ok;
    }

    // The unions whose member type is a base class of the branches ([AvroDerivedType], or [AvroUnion] on a member that
    // is not an object), with that type: the member itself, nullable, or a list's or dictionary's values (#270). And the
    // collections that are not a List<T> or a Dictionary<string, T> (#305), and dictionaries with other keys (#308).
    private static void MapMemberTypes(ITypeSymbol type, AvroSchema schema, bool unionAttribute, Dictionary<UnionSchema, string> unionTypes, Dictionary<AvroSchema, CodeGenCollectionType> collections, List<AvroSchema> entries)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
        {
            return;
        }

        type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (schema is UnionSchema union)
        {
            if ((unionAttribute && type.SpecialType != SpecialType.System_Object) || (!unionAttribute && DerivedTypes(type) is not null))
            {
                unionTypes[union] = type.ToDisplayString(s_typeFormat);
                return;
            }

            // A nullable collection: null and the collection.
            if (union.Branches.FirstOrDefault(b => b is ArraySchema or MapSchema) is not { } branch || union.Branches.Count != 2)
            {
                return;
            }

            schema = branch;
        }

        if (Collection(type) is not { } collection || schema is not (ArraySchema or MapSchema))
        {
            return;
        }

        // An array for a dictionary: its entries, with the values in the second field.
        var entry = collection.IsMap && schema is ArraySchema { Items: RecordSchema { Fields.Count: 2 } record } ? record : null;
        if (entry is not null)
        {
            entries.Add(schema);
        }
        else if (collection.IsMap != schema is MapSchema)
        {
            return;
        }

        if (collection.Kind != CodeGenCollectionType.List)
        {
            collections[schema] = collection.Kind;
        }

        var element = entry is not null ? entry.Fields[1].Schema : schema is ArraySchema array ? array.Items : ((MapSchema)schema).Values;
        MapElementTypes(collection.Element, element, unionTypes, collections, entries);
    }

    /// <summary>A member's collection type: its values' type, and whether it is a map; <see langword="null"/> for another type.</summary>
    private static (ITypeSymbol Element, bool IsMap, CodeGenCollectionType Kind)? Collection(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: not SpecialType.System_Byte } array)
        {
            return (array.ElementType, false, CodeGenCollectionType.Array);
        }

        return type is not INamedTypeSymbol { IsGenericType: true } named ? null : named.OriginalDefinition.ToDisplayString() switch
        {
            "System.Collections.Generic.List<T>" => (named.TypeArguments[0], false, CodeGenCollectionType.List),
            "System.Collections.Generic.IReadOnlyList<T>" => (named.TypeArguments[0], false, CodeGenCollectionType.ReadOnlyList),
            "System.Collections.Generic.Dictionary<TKey, TValue>" => (named.TypeArguments[1], true, CodeGenCollectionType.List),
            "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>" => (named.TypeArguments[1], true, CodeGenCollectionType.ReadOnlyList),
            _ => null,
        };
    }

    private static void MapElementTypes(ITypeSymbol type, AvroSchema schema, Dictionary<UnionSchema, string> unionTypes, Dictionary<AvroSchema, CodeGenCollectionType> collections, List<AvroSchema> entries)
    {
        if (schema is UnionSchema union && DerivedTypes(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)) is not null)
        {
            unionTypes[union] = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(s_typeFormat);
            return;
        }

        MapMemberTypes(type, schema, unionAttribute: false, unionTypes, collections, entries);
    }

    private static void Collect(AvroSchema schema, Dictionary<string, RecordSchema> records)
    {
        switch (schema)
        {
            case RecordSchema record when !records.ContainsKey(record.FullName):
                records.Add(record.FullName, record);
                foreach (var field in record.Fields)
                {
                    Collect(field.Schema, records);
                }

                break;
            case ArraySchema array:
                Collect(array.Items, records);
                break;
            case MapSchema map:
                Collect(map.Values, records);
                break;
            case UnionSchema union:
                foreach (var branch in union.Branches)
                {
                    Collect(branch, records);
                }

                break;
        }
    }

    // --- Declared types ---

    /// <summary>Checks that a type can have generated serializers: a partial class or record class, not generic, that the assembly can see.</summary>
    private bool CheckDeclaredType(INamedTypeSymbol type, List<DiagnosticInfo> sink)
    {
        var errors = sink.Count;
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsRefLikeType || type.IsAbstract || type.IsStatic
            || type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(_cancellationToken)).Any(s => s is not TypeDeclarationSyntax declaration || !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
        {
            sink.Add(At(SerializableTypeDiagnostics.NotPartial, $"{type.Name} must be a partial class, struct or record, not abstract, static or a ref struct, for [AvroSerializable] to add its serializers.", type));
        }

        for (var current = type; current is not null; current = current.ContainingType)
        {
            var problem = current.IsGenericType ? "is generic"
                : current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal ? "is not visible in the whole assembly, which registers its types when it loads: make it internal or public"
                : !SymbolEqualityComparer.Default.Equals(current, type) && current.DeclaringSyntaxReferences.Any(r => r.GetSyntax(_cancellationToken) is not TypeDeclarationSyntax declaration || !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)) ? "is not partial, which the types around an [AvroSerializable] type must be"
                : null;
            if (problem is not null)
            {
                sink.Add(At(SerializableTypeDiagnostics.GenericOrNested, $"{type.Name} can't be [AvroSerializable]: {current.Name} {problem}.", type));
                break;
            }
        }

        CheckConstructor(type, sink);
        var reserved = Creation(type) is null ? CSharpCodeGenerator.DeclaredRecordMembers : [.. CSharpCodeGenerator.DeclaredRecordMembers, .. CSharpCodeGenerator.CreationMembers];
        foreach (var member in type.GetMembers().Where(m => !m.IsImplicitlyDeclared && reserved.Contains(m.Name, StringComparer.Ordinal)))
        {
            sink.Add(At(SerializableTypeDiagnostics.ReservedName, $"{type.Name}.{member.Name} has the name of a member that [AvroSerializable] adds; rename it.", member));
        }

        return sink.Count == errors;
    }

    // --- Construction (#305) ---

    // A primary constructor's parameters must be members, since readers have nothing else to give it.
    private void CheckConstructor(INamedTypeSymbol type, List<DiagnosticInfo> sink)
    {
        if (PrimaryConstructor(type) is not { } constructor)
        {
            return;
        }

        var members = FieldMembers(type);
        foreach (var parameter in constructor.Parameters.Where(p => !p.IsOptional && members.All(m => !Sets(p, m))))
        {
            sink.Add(At(
                SerializableTypeDiagnostics.PrimaryConstructor,
                $"The parameter {parameter.Name} of {type.Name}'s primary constructor has no field: readers create the value with it, so it needs a public property of the same name (ignoring case) and type that is not [AvroIgnore], or a default value.",
                parameter));
        }
    }

    /// <summary>How readers create the type's values, or <see langword="null"/> when they assign its members one by one.</summary>
    private DeclaredCreation? Creation(INamedTypeSymbol type)
    {
        var constructor = PrimaryConstructor(type);
        var members = FieldMembers(type);
        if (constructor is null && type.TypeKind != TypeKind.Struct && !members.Any(m => m is IPropertySymbol { SetMethod.IsInitOnly: true }))
        {
            return null;
        }

        return new DeclaredCreation(constructor is not null, [.. members.Select(m => new DeclaredMember(
            Identifier(m.Name),
            MemberType(m).ToDisplayString(s_annotatedTypeFormat),
            constructor?.Parameters.FirstOrDefault(p => Sets(p, m)) is { } parameter ? Identifier(parameter.Name) : null,
            m is IFieldSymbol or IPropertySymbol { SetMethod: { IsInitOnly: false, DeclaredAccessibility: Accessibility.Public } }))]);
    }

    private IMethodSymbol? PrimaryConstructor(INamedTypeSymbol type) =>
        type.InstanceConstructors.FirstOrDefault(c => c.DeclaringSyntaxReferences.Any(r => r.GetSyntax(_cancellationToken) is TypeDeclarationSyntax { ParameterList: not null }));

    private static bool Sets(IParameterSymbol parameter, ISymbol member) =>
        string.Equals(parameter.Name, member.Name, StringComparison.OrdinalIgnoreCase) && SymbolEqualityComparer.Default.Equals(parameter.Type, MemberType(member));

    private bool HasRequiredMembers(INamedTypeSymbol type)
    {
        if (_compilation.GetTypeByMetadataName("System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute") is null)
        {
            return false;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers().Any(m => m is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }))
            {
                return true;
            }
        }

        return false;
    }

    private void WriteRecord(INamedTypeSymbol type)
    {
        var attribute = type.GetAttributes().First(a => Is(a, AttributeName));
        var name = Named<string>(attribute, "Name") ?? type.Name;
        var ns = Named<string>(attribute, "Namespace") ?? Namespace(type);
        var fullName = ns is null ? name : ns + "." + name;
        if (!Define(fullName, type, type))
        {
            return;
        }

        CheckName(name, ns, type);
        var members = Members(type);
        var record = new RecordInfo(type, fullName);
        _records.Add(record);

        Json.WriteStartObject();
        Json.WriteString("type", "record");
        Json.WriteString("name", name);
        Json.WriteString("namespace", ns ?? string.Empty);
        WriteDoc(Named<string>(attribute, "Doc") ?? Summary(type));
        WriteAliases(type);
        Json.WriteStartArray("fields");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var flattening = new List<INamedTypeSymbol> { type };
        foreach (var member in members)
        {
            WriteMember(record, member, Naming(attribute), names, string.Empty, flattening);
        }

        Json.WriteEndArray();
        Json.WriteEndObject();
    }

    private int Naming(AttributeData serializable) =>
        serializable.NamedArguments.Any(a => string.Equals(a.Key, "FieldNames", StringComparison.Ordinal))
            ? Named<int?>(serializable, "FieldNames") ?? 0
            : _assemblyNaming;

    // A field, or the fields of a flattened member's type in its place (#270).
    private void WriteMember(RecordInfo record, ISymbol member, int naming, HashSet<string> names, string prefix, List<INamedTypeSymbol> flattening)
    {
        var path = prefix + Identifier(member.Name);
        if (Attribute(member, FlattenAttribute) is null)
        {
            record.Members.Add(member);
            record.Paths.Add(path);
            WriteField(member, naming, names);
            return;
        }

        if (FlattenedType(member, flattening) is not { } type)
        {
            return;
        }

        record.Flattened.Add(new DeclaredFlattened(path, type.ToDisplayString(s_typeFormat)));
        var innerNaming = Naming(type.GetAttributes().First(a => Is(a, AttributeName)));
        flattening.Add(type);
        foreach (var inner in Members(type))
        {
            WriteMember(record, inner, innerNaming, names, path + ".", flattening);
        }

        flattening.RemoveAt(flattening.Count - 1);
    }

    // The type of a flattened member, or null after reporting why it can't be flattened.
    private INamedTypeSymbol? FlattenedType(ISymbol member, List<INamedTypeSymbol> flattening)
    {
        foreach (var attribute in s_valueAttributes.Where(a => Attribute(member, a) is not null))
        {
            var shortName = attribute.Substring(Attributes.Length, attribute.Length - Attributes.Length - "Attribute".Length);
            Report(SerializableTypeDiagnostics.MisappliedAttribute, $"[{shortName}] does not apply to {member.Name}, whose fields are flattened into the record by [AvroFlatten]: remove it, or put it on the flattened type's members.", member);
        }

        var type = MemberType(member);
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } || type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            Report(SerializableTypeDiagnostics.FlattenMismatch, $"{member.Name} is nullable, but [AvroFlatten] puts its fields into the record, which then always has them: make it not nullable.", member);
            return null;
        }

        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class } named || named.GetAttributes().All(a => !Is(a, AttributeName)))
        {
            Report(SerializableTypeDiagnostics.FlattenMismatch, $"[AvroFlatten] is for a member of an [AvroSerializable] class; {member.Name} is a {type.ToDisplayString()}.", member);
            return null;
        }

        if (flattening.Contains(named, SymbolEqualityComparer.Default))
        {
            Report(SerializableTypeDiagnostics.FlattenMismatch, $"[AvroFlatten] on {member.Name} flattens {named.Name} into itself.", member);
            return null;
        }

        if (Creation(named) is not null)
        {
            Report(SerializableTypeDiagnostics.FlattenMismatch, $"[AvroFlatten] on {member.Name} needs {named.Name} to have settable members, which readers assign one by one: it has a primary constructor or init-only members.", member);
            return null;
        }

        var accessible = named.InstanceConstructors.Any(c => c.Parameters.IsEmpty
            && (c.DeclaredAccessibility == Accessibility.Public
                || (c.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal && SymbolEqualityComparer.Default.Equals(c.ContainingAssembly, _compilation.Assembly))));
        if (!accessible || !CheckDeclaredType(named, []))
        {
            Report(SerializableTypeDiagnostics.FlattenMismatch, $"[AvroFlatten] on {member.Name} needs {named.Name} to have a parameterless constructor, which readers create it with, and an [AvroSerializable] without errors.", member);
            return null;
        }

        return named;
    }

    /// <summary>The fields' members, base types first, in order of declaration.</summary>
    private List<ISymbol> FieldMembers(INamedTypeSymbol type) => FieldMembers(type, out _);

    private List<ISymbol> FieldMembers(INamedTypeSymbol type, out bool ambiguous)
    {
        var parameters = PrimaryConstructor(type)?.Parameters ?? [];
        var chain = new Stack<INamedTypeSymbol>();
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            chain.Push(current);
        }

        var members = new List<ISymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        ambiguous = false;
        while (chain.Count > 0)
        {
            var declared = chain.Pop().GetMembers().Where(m => IsField(m, parameters)).Where(m => seen.Add(m.Name)).ToList();
            ambiguous |= declared.SelectMany(m => m.DeclaringSyntaxReferences).Select(r => r.SyntaxTree).Distinct().Count() > 1;
            members.AddRange(declared);
        }

        return members;
    }

    /// <summary>The fields' members, in the order of <c>[AvroFieldPosition]</c> where they have it.</summary>
    private List<ISymbol> Members(INamedTypeSymbol type)
    {
        var members = FieldMembers(type, out var ambiguous);
        var orders = members.Select(m => Constructor<int?>(Attribute(m, FieldPositionAttribute)) ?? -1).ToList();
        if (!ambiguous && orders.All(o => o < 0))
        {
            return members;
        }

        if (orders.Any(o => o < 0) || orders.Distinct().Count() != orders.Count)
        {
            Report(
                SerializableTypeDiagnostics.AmbiguousOrder,
                $"The fields of {type.Name} are declared in more than one file, or some have [AvroFieldPosition(n)]: give every field a distinct [AvroFieldPosition(n)], since the compiler doesn't fix the order across files.",
                type);
            return members;
        }

        return [.. members.Select((m, i) => (Member: m, Order: orders[i])).OrderBy(p => p.Order).Select(p => p.Member)];
    }

    // Public fields and public properties that readers can set: with a setter, in an object initializer (init), or, for a
    // property without either, through the primary constructor's parameter of that name.
    private static bool IsField(ISymbol member, ImmutableArray<IParameterSymbol> parameters)
    {
        if (member.IsStatic || member.IsImplicitlyDeclared || member.DeclaredAccessibility != Accessibility.Public || Attribute(member, IgnoreAttribute) is not null)
        {
            return false;
        }

        switch (member)
        {
            case IPropertySymbol { IsIndexer: false, GetMethod.DeclaredAccessibility: Accessibility.Public, SetMethod: { } setter } property:
                return setter.DeclaredAccessibility == Accessibility.Public || parameters.Any(p => Sets(p, property));
            case IPropertySymbol { IsIndexer: false, GetMethod.DeclaredAccessibility: Accessibility.Public, SetMethod: null } property:
                return parameters.Any(p => Sets(p, property));
            case IFieldSymbol { IsConst: false, IsReadOnly: false }:
                return true;
            default:
                return false;
        }
    }

    private void WriteField(ISymbol member, int naming, HashSet<string> names)
    {
        var name = Constructor<string>(Attribute(member, NameAttribute)) ?? (naming == CamelCase ? JsonNamingPolicy.CamelCase.ConvertName(member.Name) : member.Name);
        if (!AvroNames.IsValidName(name.AsSpan()))
        {
            Report(SerializableTypeDiagnostics.InvalidName, $"'{name}', the field name of {member.Name}, is not a valid Avro name ([A-Za-z_][A-Za-z0-9_]*); rename it with [AvroName].", member);
        }

        if (!names.Add(name))
        {
            Report(SerializableTypeDiagnostics.DuplicateName, $"Two members have the Avro field name '{name}'.", member);
        }

        Json.WriteStartObject();
        Json.WriteString("name", name);
        Json.WritePropertyName("type");
        var nullable = WriteMemberSchema(member, MemberType(member));
        WriteDoc(Constructor<string>(Attribute(member, DocAttribute)) ?? Summary(member));
        if (Constructor<string>(Attribute(member, DefaultAttribute)) is { } json)
        {
            WriteDefault(json, member);
        }
        else if (nullable)
        {
            Json.WriteNull("default");
        }

        WriteAliases(member);
        Json.WriteEndObject();
    }

    private void WriteDefault(string json, ISymbol member)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            Json.WritePropertyName("default");
            document.RootElement.WriteTo(Json);

            // The schema's int would take it, and reading the member would then fail.
            var type = MemberType(member) is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : MemberType(member);
            if (ConverterFor(type, member) is null && NarrowInteger(type) is { } narrow && document.RootElement.ValueKind == JsonValueKind.Number
                && document.RootElement.TryGetInt64(out var number) && (number < narrow.Min || number > narrow.Max))
            {
                Report(SerializableTypeDiagnostics.InvalidDefault, $"The [AvroDefault] of {member.Name} is {json}, which is outside the range of {narrow.Name}.", member);
            }
        }
        catch (JsonException ex)
        {
            Report(SerializableTypeDiagnostics.InvalidDefault, $"The [AvroDefault] of {member.Name} is not JSON: {ex.Message}", member);
        }
    }

    // --- Member schemas ---

    /// <summary>Writes a member's schema; returns whether it is nullable (a union with null first).</summary>
    private bool WriteMemberSchema(ISymbol member, ITypeSymbol type)
    {
        var (outer, outerUsed) = (_memberConverter, _memberConverterUsed);
        _memberConverter = Attribute(member, ConverterAttribute) is { } converter ? MemberConverter(member, converter) : null;
        _memberConverterUsed = false;
        try
        {
            var nullable = WriteMemberValue(member, type);
            if (_memberConverter is { } unused && !_memberConverterUsed)
            {
                Report(
                    SerializableTypeDiagnostics.InvalidConverter,
                    $"The converter {unused.Converter.Name} of {member.Name} converts {unused.Value.ToDisplayString()}, but {member.Name} is a {type.ToDisplayString()}: [AvroConverter] is for a member of the converter's TValue, or a list or a dictionary of it.",
                    member);
            }

            return nullable;
        }
        finally
        {
            (_memberConverter, _memberConverterUsed) = (outer, outerUsed);
        }
    }

    private bool WriteMemberValue(ISymbol member, ITypeSymbol type)
    {
        var attributes = new MemberAttributes(member);
        if (Attribute(member, UnionAttribute) is { } union)
        {
            return WriteUnion(member, type, union);
        }

        var nullable = false;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableValue)
        {
            nullable = true;
            type = nullableValue.TypeArguments[0];
        }
        else if (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            nullable = true;
            type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

        if (DerivedTypes(type) is { } derived)
        {
            WriteBranches(member, type, derived, nullable, $"[AvroDerivedType] list of {type.Name}");
            attributes.ReportUnused(this);
            return nullable;
        }

        if (nullable)
        {
            Json.WriteStartArray();
            Json.WriteStringValue("null");
        }

        WriteValue(type, member, attributes);
        if (nullable)
        {
            Json.WriteEndArray();
        }

        attributes.ReportUnused(this);
        return nullable;
    }

    /// <summary>The types an <c>[AvroDerivedType]</c> base lists, in order, or <see langword="null"/> for another type.</summary>
    private static List<ITypeSymbol?>? DerivedTypes(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface } named)
        {
            return null;
        }

        var derived = named.GetAttributes().Where(a => Is(a, DerivedTypeAttribute)).Select(a => a.ConstructorArguments.FirstOrDefault().Value as ITypeSymbol).ToList();
        return derived.Count == 0 ? null : derived;
    }

    private static bool DerivesFrom(ITypeSymbol type, ITypeSymbol baseType) =>
        baseType.TypeKind == TypeKind.Interface
            ? type.AllInterfaces.Contains(baseType, SymbolEqualityComparer.Default)
            : BaseTypes(type).Contains(baseType, SymbolEqualityComparer.Default);

    private static IEnumerable<ITypeSymbol> BaseTypes(ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current;
        }
    }

    /// <summary>
    /// A union of record types, with null first when <paramref name="nullable"/>. Each must derive from
    /// <paramref name="baseType"/> (when it isn't <see langword="null"/>, for <c>object</c>), and none from one before it,
    /// which a value of it would be written as.
    /// </summary>
    private void WriteBranches(ISymbol member, ITypeSymbol? baseType, List<ITypeSymbol?> branches, bool nullable, string list)
    {
        Json.WriteStartArray();
        if (nullable)
        {
            Json.WriteStringValue("null");
        }

        if (branches.Count == 0)
        {
            Report(SerializableTypeDiagnostics.UnionMismatch, $"The {list} of {member.Name} has no types.", member);
        }

        for (var i = 0; i < branches.Count; i++)
        {
            var branch = branches[i];
            if (branch is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } branchType || (baseType is not null && !DerivesFrom(branchType, baseType)))
            {
                var required = baseType is null ? "an [AvroSerializable] type" : $"an [AvroSerializable] type that derives from {baseType.Name}";
                Report(SerializableTypeDiagnostics.UnionMismatch, $"The {list} of {member.Name} has {branch?.ToDisplayString() ?? "a type that doesn't exist"}, which is not {required}.", member);
                Json.WriteStringValue("null");
                continue;
            }

            if (branches.Take(i).OfType<INamedTypeSymbol>().FirstOrDefault(earlier => DerivesFrom(branchType, earlier)) is { } before)
            {
                Report(
                    SerializableTypeDiagnostics.UnionMismatch,
                    SymbolEqualityComparer.Default.Equals(before, branchType)
                        ? $"The {list} of {member.Name} has {branchType.Name} twice."
                        : $"The {list} of {member.Name} has {branchType.Name} after {before.Name}, which it derives from, so a {branchType.Name} would be written as a {before.Name}: list {branchType.Name} first.",
                    member);
            }

            WriteRecordReference(branchType, member);
        }

        Json.WriteEndArray();
    }

    private bool WriteUnion(ISymbol member, ITypeSymbol type, AttributeData union)
    {
        // An object, or a base class or interface of the branches (#270).
        var unannotated = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        ITypeSymbol? baseType = null;
        if (unannotated.SpecialType != SpecialType.System_Object)
        {
            if (unannotated is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface, SpecialType: SpecialType.None })
            {
                Report(SerializableTypeDiagnostics.UnionMismatch, $"[AvroUnion] is for object members, or members of a base class or interface of its types; {member.Name} is a {type.ToDisplayString()}.", member);
            }

            baseType = unannotated;
        }

        var nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
        var branches = union.ConstructorArguments.FirstOrDefault();
        WriteBranches(member, baseType, branches.Kind == TypedConstantKind.Array && !branches.Values.IsDefault ? [.. branches.Values.Select(b => b.Value as ITypeSymbol)] : [], nullable, "[AvroUnion]");
        return nullable;
    }

    private void WriteValue(ITypeSymbol type, ISymbol member, MemberAttributes? attributes)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (ConverterFor(type, member) is { } converter)
        {
            WriteConverted(member, attributes, converter);
            return;
        }
        if (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte, Rank: 1 })
        {
            WriteBytes(member, attributes);
            return;
        }

        if (WritePrimitive(type, member, attributes))
        {
            return;
        }

        if (type.SpecialType == SpecialType.System_Decimal)
        {
            WriteDecimal(member, attributes);
            return;
        }

        if (WriteCollection(type, member, attributes))
        {
            return;
        }

        if (type is INamedTypeSymbol named && WriteNamed(named, member, attributes))
        {
            return;
        }

        Report(
            SerializableTypeDiagnostics.UnsupportedType,
            $"{member.Name} is a {type.ToDisplayString()}, which has no Avro mapping. Supported: bool, sbyte, byte, short, ushort, int, uint, long, float, double, string, byte[], decimal, Guid, DateOnly, TimeOnly, DateTimeOffset, DateTime (with [AvroLogicalType]), enums, [AvroSerializable] classes and structs, List<T>, T[], IReadOnlyList<T>, Dictionary<string, T>, IReadOnlyDictionary<string, T>, dictionaries with other keys (with [AvroEntries]), their nullable forms, and object with [AvroUnion].",
            member);
        Json.WriteStringValue("null");
    }

    private bool WritePrimitive(ITypeSymbol type, ISymbol member, MemberAttributes? attributes)
    {
        var primitive = type.SpecialType switch
        {
            SpecialType.System_Boolean => "boolean",
            SpecialType.System_Int32 => "int",
            SpecialType.System_Int64 => "long",
            SpecialType.System_Single => "float",
            SpecialType.System_Double => "double",
            SpecialType.System_String => "string",
            _ => null,
        };
        if (primitive is not null)
        {
            if (attributes?.LogicalType is { } logicalType && primitive is "int" or "long" or "string")
            {
                attributes.LogicalTypeUsed = true;
                WriteRawLogical(member, primitive, Constructor<string>(logicalType));
                return true;
            }

            Json.WriteStringValue(primitive);
            return true;
        }

        if (NarrowInteger(type) is not { } narrow)
        {
            return false;
        }

        Json.WriteStartObject();
        Json.WriteString("type", narrow.Avro);
        Json.WriteString(LogicalTypes.TypeProperty, narrow.Name);
        Json.WriteEndObject();
        return true;
    }

    // An integer type narrower than the Avro type that holds all of its values.
    private static (string Avro, string Name, long Min, long Max)? NarrowInteger(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_SByte => ("int", "sbyte", sbyte.MinValue, sbyte.MaxValue),
        SpecialType.System_Byte => ("int", "byte", byte.MinValue, byte.MaxValue),
        SpecialType.System_Int16 => ("int", "short", short.MinValue, short.MaxValue),
        SpecialType.System_UInt16 => ("int", "ushort", ushort.MinValue, ushort.MaxValue),
        SpecialType.System_UInt32 => ("long", "uint", uint.MinValue, uint.MaxValue),
        _ => null,
    };

    // The member's [AvroConverter], when it converts this type; otherwise an [assembly: AvroLogicalTypeConverter] for it.
    private TypeConverter? ConverterFor(ITypeSymbol type, ISymbol member)
    {
        if (_converting)
        {
            return null;
        }

        if (_memberConverter is { } own && SymbolEqualityComparer.Default.Equals(own.Value, type))
        {
            _memberConverterUsed = true;
            return own;
        }

        if (!AssemblyConverters().TryGetValue(type, out var converters))
        {
            return null;
        }

        if (converters.Count > 1)
        {
            Report(
                SerializableTypeDiagnostics.InvalidConverter,
                $"{member.Name} is a {type.ToDisplayString()}, which more than one [assembly: AvroLogicalTypeConverter] converts ({string.Join(", ", converters.Select(c => c.Converter.Name))}): give the member [AvroConverter].",
                member);
        }

        return converters[0];
    }

    private Dictionary<ITypeSymbol, List<TypeConverter>> AssemblyConverters()
    {
        if (_assemblyConverters is null)
        {
            _assemblyConverters = new(SymbolEqualityComparer.Default);
            var contract = _compilation.GetTypeByMetadataName(ConverterResolver.ContractName);

            // A converter that doesn't fit is reported by the generator of schema files, which reads the same attributes.
            foreach (var (name, type) in ConverterResolver.AssemblyConverters(_compilation))
            {
                if (ConverterResolver.Contract(type, contract, out _) is { } implemented)
                {
                    var converter = new TypeConverter(type!, implemented, name);
                    if (!_assemblyConverters.TryGetValue(converter.Value, out var list))
                    {
                        _assemblyConverters.Add(converter.Value, list = []);
                    }

                    list.Add(converter);
                }
            }
        }

        return _assemblyConverters;
    }

    private TypeConverter? MemberConverter(ISymbol member, AttributeData attribute)
    {
        var type = Constructor<INamedTypeSymbol>(attribute);
        if (ConverterResolver.Contract(type, _compilation.GetTypeByMetadataName(ConverterResolver.ContractName), out var error) is not { } implemented)
        {
            Report(SerializableTypeDiagnostics.InvalidConverter, $"The converter {type?.ToDisplayString() ?? "(none)"} of {member.Name} {error}", member);
            return null;
        }

        return new TypeConverter(type!, implemented, null);
    }

    // A converted value: TAvro's schema with the member's other attributes, annotated with the converter (and the
    // logical type of an [assembly: AvroLogicalTypeConverter]), so CodeGen reads and writes the value through it.
    private void WriteConverted(ISymbol member, MemberAttributes? attributes, TypeConverter converter)
    {
        var outer = Json;
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            Json = json;
            _converting = true;
            try
            {
                WriteValue(converter.Avro, member, attributes);
            }
            finally
            {
                _converting = false;
                Json = outer;
            }
        }

        using var schema = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer.GetBuffer(), 0, (int)buffer.Length));
        WriteAnnotated(schema.RootElement, member, converter);
    }

    private void WriteAnnotated(JsonElement root, ISymbol member, TypeConverter converter)
    {
        var type = root.ValueKind == JsonValueKind.String ? root.GetString()
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var inner) && inner.ValueKind == JsonValueKind.String ? inner.GetString()
            : null;
        if (type is not ("boolean" or "int" or "long" or "float" or "double" or "bytes" or "string") && !(type is "fixed" && root.ValueKind == JsonValueKind.Object))
        {
            Report(
                SerializableTypeDiagnostics.InvalidConverter,
                $"The converter {converter.Converter.Name} of {member.Name} converts from {converter.Avro.ToDisplayString()}, which is not an Avro primitive, bytes or a fixed type defined here: a converter's TAvro is a value's type without it.",
                member);
            Json.WriteStringValue("null");
            return;
        }

        Json.WriteStartObject();
        if (root.ValueKind == JsonValueKind.String)
        {
            Json.WriteString("type", type);
        }
        else
        {
            foreach (var property in root.EnumerateObject())
            {
                property.WriteTo(Json);
            }
        }

        if (converter.LogicalType is { } logicalType)
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("logicalType", out var written))
            {
                if (!string.Equals(written.GetString(), logicalType, StringComparison.Ordinal))
                {
                    Report(
                        SerializableTypeDiagnostics.InvalidConverter,
                        $"{member.Name} is converted by {converter.Converter.Name} for the logical type '{logicalType}', but its {converter.Avro.ToDisplayString()} is written as '{written.GetString()}': change the member's [AvroLogicalType], or give it [AvroConverter].",
                        member);
                }
            }
            else
            {
                Json.WriteString("logicalType", logicalType);
            }
        }

        var described = ConverterResolver.Describe(converter.Converter, converter.Contract);
        var name = described[..described.IndexOf('\t')];
        Json.WriteString(LogicalTypes.ConverterProperty, name.StartsWith("global::", StringComparison.Ordinal) ? name["global::".Length..] : name);
        _converters[name] = ConverterResolver.Converter(described.Split('\t'), 0);
        Json.WriteEndObject();
    }

    private bool WriteNamed(INamedTypeSymbol type, ISymbol member, MemberAttributes? attributes)
    {
        var name = type.ToDisplayString();
        switch (name)
        {
            case "System.Guid":
                WriteGuid(member, attributes);
                return true;
            case "System.DateTimeOffset":
                WriteLogical(member, attributes, "timestamp-micros", ["timestamp-millis", "timestamp-micros"]);
                return true;
            case "System.DateTime":
                WriteLogical(member, attributes, null, ["local-timestamp-millis", "local-timestamp-micros", "date"]);
                return true;
            case "System.DateOnly":
                WriteLogical(member, attributes, "date", ["date"]);
                return true;
            case "System.TimeOnly":
                WriteLogical(member, attributes, "time-micros", ["time-millis", "time-micros"]);
                return true;
            case "System.TimeSpan":
                WriteLogical(member, attributes, null, ["time-millis", "time-micros"]);
                return true;
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            WriteEnum(type, member);
            return true;
        }

        if (type.SpecialType == SpecialType.None && (type.TypeKind == TypeKind.Class || (type.TypeKind == TypeKind.Struct && Attribute(type, AttributeName) is not null)))
        {
            WriteRecordReference(type, member);
            return true;
        }

        return false;
    }

    private bool WriteCollection(ITypeSymbol type, ISymbol member, MemberAttributes? attributes)
    {
        if (Collection(type) is not { } collection)
        {
            return false;
        }

        if (!collection.IsMap && collection.Element.SpecialType == SpecialType.System_Byte)
        {
            Report(SerializableTypeDiagnostics.UnsupportedType, $"{member.Name} has a {type.ToDisplayString()}, which would be an array of int, a number for each byte: use byte[] for Avro's bytes.", member);
        }

        if (collection.IsMap && type is INamedTypeSymbol { TypeArguments: [{ SpecialType: not SpecialType.System_String } key, _] })
        {
            if (attributes?.Entries is { } entries)
            {
                attributes.EntriesUsed = true;
                WriteEntries(key, collection.Element, member, entries);
                return true;
            }

            var hint = !IsEntryKey(key) ? string.Empty
                : attributes is null ? " [AvroEntries] is for a member that is such a dictionary itself, not for one inside another collection."
                : " Give the member [AvroEntries] to write an array of key and value records.";
            Report(SerializableTypeDiagnostics.UnsupportedType, $"{member.Name} has a dictionary with {key.ToDisplayString()} keys; Avro maps have string keys.{hint}", member);
        }

        Json.WriteStartObject();
        Json.WriteString("type", collection.IsMap ? "map" : "array");
        Json.WritePropertyName(collection.IsMap ? "values" : "items");
        WriteElement(collection.Element, member);
        Json.WriteEndObject();
        return true;
    }

    private static bool IsEntryKey(ITypeSymbol key) =>
        key.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64 || key.TypeKind == TypeKind.Enum || key.ToDisplayString() is "System.Guid" or "System.DateOnly";

    /// <summary>A dictionary as an array of records of a key and a value (#308), as Java's reflection writes one.</summary>
    private void WriteEntries(ITypeSymbol key, ITypeSymbol value, ISymbol member, AttributeData attribute)
    {
        if (!IsEntryKey(key))
        {
            Report(SerializableTypeDiagnostics.UnsupportedType, $"{member.Name} is a dictionary with {key.ToDisplayString()} keys; [AvroEntries] takes int, long, Guid, DateOnly and enum keys.", member);
            Json.WriteStringValue("null");
            return;
        }

        var type = member.ContainingType;
        var name = Named<string>(attribute, "Name") ?? (Constructor<string>(Attribute(type, NameAttribute)) ?? type.Name) + member.Name + "Entry";
        var ns = Named<string>(attribute, "Namespace") ?? CurrentNamespace(member);
        Json.WriteStartObject();
        Json.WriteString("type", "array");
        Json.WritePropertyName("items");
        if (Define(ns is null ? name : ns + "." + name, member, member))
        {
            CheckName(name, ns, member);
            Json.WriteStartObject();
            Json.WriteString("type", "record");
            Json.WriteString("name", name);
            Json.WriteString("namespace", ns ?? string.Empty);
            Json.WriteStartArray("fields");
            Json.WriteStartObject();
            Json.WriteString("name", "key");
            Json.WritePropertyName("type");

            // The member's converter is for its values.
            var converter = _memberConverter;
            _memberConverter = null;
            WriteElement(key, member);
            _memberConverter = converter;
            Json.WriteEndObject();
            Json.WriteStartObject();
            Json.WriteString("name", "value");
            Json.WritePropertyName("type");
            WriteElement(value, member);
            Json.WriteEndObject();
            Json.WriteEndArray();
            Json.WriteEndObject();
        }

        Json.WriteEndObject();
    }

    /// <summary>An array's items or a map's values: nullable forms, but no member attributes.</summary>
    private void WriteElement(ITypeSymbol type, ISymbol member)
    {
        var nullable = false;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableValue)
        {
            nullable = true;
            type = nullableValue.TypeArguments[0];
        }
        else if (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            nullable = true;
            type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

        if (DerivedTypes(type) is { } derived)
        {
            WriteBranches(member, type, derived, nullable, $"[AvroDerivedType] list of {type.Name}");
            return;
        }

        if (nullable)
        {
            Json.WriteStartArray();
            Json.WriteStringValue("null");
        }

        WriteValue(type, member, null);
        if (nullable)
        {
            Json.WriteEndArray();
        }
    }

    private void WriteBytes(ISymbol member, MemberAttributes? attributes)
    {
        if (attributes?.Fixed is not { } fixedAttribute)
        {
            Json.WriteStringValue("bytes");
            return;
        }

        attributes.FixedUsed = true;
        var fullName = WriteFixed(member, fixedAttribute, Constructor<int?>(fixedAttribute) ?? 0, logicalType: null);
        if (fullName is not null && !_byteArrayFixed.Contains(fullName, StringComparer.Ordinal))
        {
            _byteArrayFixed.Add(fullName);
        }
    }

    private void WriteGuid(ISymbol member, MemberAttributes? attributes)
    {
        if (attributes?.Fixed is { } fixedAttribute)
        {
            attributes.FixedUsed = true;
            var size = Constructor<int?>(fixedAttribute) ?? 0;
            if (size != 16)
            {
                Report(SerializableTypeDiagnostics.MisappliedAttribute, $"A Guid is 16 bytes; the [AvroFixed] of {member.Name} says {size.ToString(CultureInfo.InvariantCulture)}.", member);
            }

            WriteFixed(member, fixedAttribute, 16, "uuid");
            return;
        }

        WriteLogicalSchema("string", "uuid");
    }

    private void WriteDecimal(ISymbol member, MemberAttributes? attributes)
    {
        if (attributes?.Decimal is not { } decimalAttribute)
        {
            Report(SerializableTypeDiagnostics.DecimalWithoutPrecision, $"{member.Name} is a decimal: give its precision and scale with [AvroDecimal(precision, scale)], since Avro's decimal has no default.", member);
            Json.WriteStringValue("null");
            return;
        }

        attributes.DecimalUsed = true;
        var arguments = decimalAttribute.ConstructorArguments;
        var precision = arguments.Length > 0 && arguments[0].Value is int p ? p : 0;
        var scale = arguments.Length > 1 && arguments[1].Value is int s ? s : 0;
        if (precision is < 1 or > 28 || scale < 0 || scale > precision)
        {
            Report(SerializableTypeDiagnostics.MisappliedAttribute, $"The [AvroDecimal] of {member.Name} needs a precision of 1 to 28 (System.Decimal's digits) and a scale of 0 to the precision.", member);
        }

        if (attributes.Fixed is { } fixedAttribute)
        {
            attributes.FixedUsed = true;
            WriteFixed(member, fixedAttribute, Constructor<int?>(fixedAttribute) ?? 0, "decimal", precision, scale);
            return;
        }

        Json.WriteStartObject();
        Json.WriteString("type", "bytes");
        Json.WriteString("logicalType", "decimal");
        Json.WriteNumber("precision", precision);
        Json.WriteNumber("scale", scale);
        Json.WriteEndObject();
    }

    /// <summary>Writes a fixed type, or a reference to one already written; returns its full name.</summary>
    private string? WriteFixed(ISymbol member, AttributeData fixedAttribute, int size, string? logicalType, int precision = 0, int scale = 0)
    {
        var name = Named<string>(fixedAttribute, "Name") ?? member.Name;
        var ns = Named<string>(fixedAttribute, "Namespace") ?? CurrentNamespace(member);
        var fullName = ns is null ? name : ns + "." + name;
        if (_fixedSizes.TryGetValue(fullName, out var existing))
        {
            if (existing != size)
            {
                Report(SerializableTypeDiagnostics.NameCollision, $"The fixed type {fullName} of {member.Name} is defined with another size elsewhere; give it another name with [AvroFixed(Name = ...)].", member);
            }

            Json.WriteStringValue(fullName);
            return fullName;
        }

        if (!Define(fullName, member, member))
        {
            return null;
        }

        CheckName(name, ns, member);
        _fixedSizes.Add(fullName, size);
        Json.WriteStartObject();
        Json.WriteString("type", "fixed");
        Json.WriteString("name", name);
        Json.WriteString("namespace", ns ?? string.Empty);
        Json.WriteNumber("size", size);
        if (logicalType is not null)
        {
            Json.WriteString("logicalType", logicalType);
        }

        if (string.Equals(logicalType, "decimal", StringComparison.Ordinal))
        {
            Json.WriteNumber("precision", precision);
            Json.WriteNumber("scale", scale);
        }

        Json.WriteEndObject();
        return fullName;
    }

    private void WriteLogical(ISymbol member, MemberAttributes? attributes, string? defaultType, string[] allowed)
    {
        var logical = defaultType;
        if (attributes?.LogicalType is { } logicalAttribute)
        {
            attributes.LogicalTypeUsed = true;
            logical = Constructor<string>(logicalAttribute);
        }

        if (logical is null)
        {
            var dateTime = string.Equals(MemberType(member).WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(), "System.DateTime", StringComparison.Ordinal);
            Report(
                dateTime ? SerializableTypeDiagnostics.DateTimeWithoutLogicalType : SerializableTypeDiagnostics.UnsupportedType,
                dateTime
                    ? $"{member.Name} is a DateTime, whose Kind leaves UTC and local time ambiguous: use DateTimeOffset for a UTC timestamp, or give [AvroLogicalType(\"local-timestamp-micros\")] (or -millis) for local time."
                    : $"{member.Name} needs [AvroLogicalType] with one of: {string.Join(", ", allowed)}.",
                member);
            Json.WriteStringValue("null");
            return;
        }

        if (!allowed.Contains(logical, StringComparer.Ordinal))
        {
            Report(SerializableTypeDiagnostics.MisappliedAttribute, $"The logical type '{logical}' does not apply to {member.Name}; it takes {string.Join(", ", allowed)}.", member);
        }

        var underlying = logical switch
        {
            "date" or "time-millis" => "int",
            "uuid" => "string",
            _ => "long",
        };
        WriteLogicalSchema(underlying, logical);
    }

    // A logical type on a raw number or string: the member keeps the underlying value ("avrosharp.logicalType": "raw"),
    // for values .NET's types can't hold, such as a timestamp of Long.MaxValue.
    private void WriteRawLogical(ISymbol member, string primitive, string? logical)
    {
        var allowed = primitive switch
        {
            "int" => new[] { "date", "time-millis" },
            "long" => ["time-micros", "timestamp-millis", "timestamp-micros", "timestamp-nanos", "local-timestamp-millis", "local-timestamp-micros", "local-timestamp-nanos"],
            _ => ["uuid"],
        };
        if (logical is null || !allowed.Contains(logical, StringComparer.Ordinal))
        {
            Report(SerializableTypeDiagnostics.MisappliedAttribute, $"The logical type '{logical}' does not apply to {member.Name}, a {primitive}; it takes {string.Join(", ", allowed)}.", member);
            Json.WriteStringValue(primitive);
            return;
        }

        Json.WriteStartObject();
        Json.WriteString("type", primitive);
        Json.WriteString("logicalType", logical);
        Json.WriteString("avrosharp.logicalType", "raw");
        Json.WriteEndObject();
    }

    private void WriteLogicalSchema(string type, string logicalType)
    {
        Json.WriteStartObject();
        Json.WriteString("type", type);
        Json.WriteString("logicalType", logicalType);
        Json.WriteEndObject();
    }

    private void WriteRecordReference(INamedTypeSymbol type, ISymbol member)
    {
        if (type.GetAttributes().All(a => !Is(a, AttributeName)))
        {
            Report(SerializableTypeDiagnostics.NotSerializable, $"{member.Name} uses {type.Name}, which is not [AvroSerializable]: add the attribute to it.", member);
            Json.WriteStringValue("null");
            return;
        }

        if (_records.Any(r => SymbolEqualityComparer.Default.Equals(r.Type, type)))
        {
            Json.WriteStringValue(_records.First(r => SymbolEqualityComparer.Default.Equals(r.Type, type)).FullName);
            return;
        }

        // The type reports its own errors; here, only that it can't be used yet.
        if (!CheckDeclaredType(type, []))
        {
            Report(SerializableTypeDiagnostics.NotSerializable, $"{member.Name} uses {type.Name}, whose [AvroSerializable] has errors.", member);
            Json.WriteStringValue("null");
            return;
        }

        WriteRecord(type);
    }

    private void WriteEnum(INamedTypeSymbol type, ISymbol member)
    {
        var name = Constructor<string>(Attribute(type, NameAttribute)) ?? type.Name;
        var ns = Namespace(type);
        var fullName = ns is null ? name : ns + "." + name;
        if (!Define(fullName, type, member))
        {
            return;
        }

        CheckName(name, ns, type);
        var symbols = type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).ToList();
        _enums.Add(new DeclaredEnum(fullName, ns, ContainingTypes(type) + type.Name, MembersByName(type, symbols)));
        string? fallback = null;
        Json.WriteStartObject();
        Json.WriteString("type", "enum");
        Json.WriteString("name", name);
        Json.WriteString("namespace", ns ?? string.Empty);
        WriteDoc(Constructor<string>(Attribute(type, DocAttribute)) ?? Summary(type));
        WriteAliases(type);
        Json.WriteStartArray("symbols");
        for (var i = 0; i < symbols.Count; i++)
        {
            var symbol = Constructor<string>(Attribute(symbols[i], NameAttribute)) ?? symbols[i].Name;
            if (!AvroNames.IsValidName(symbol.AsSpan()))
            {
                Report(SerializableTypeDiagnostics.InvalidName, $"'{symbol}' is not a valid Avro enum symbol; rename it with [AvroName].", symbols[i]);
            }

            if (Attribute(symbols[i], EnumDefaultAttribute) is not null)
            {
                fallback = symbol;
            }

            Json.WriteStringValue(symbol);
        }

        Json.WriteEndArray();
        if (fallback is not null)
        {
            Json.WriteString("default", fallback);
        }

        Json.WriteEndObject();
    }

    // The members of an enum whose values aren't 0, 1, 2 and so on, which is written by name; null when they are, and the
    // numbers are the positions. A long or ulong may hold a number whose low half is a position, so it goes by name too.
    private List<DeclaredEnumMember>? MembersByName(INamedTypeSymbol type, List<IFieldSymbol> symbols)
    {
        if (symbols.Count == 0)
        {
            return null;
        }

        var values = symbols.ConvertAll(s => Convert.ToDecimal(s.ConstantValue, CultureInfo.InvariantCulture));
        var misplaced = Enumerable.Range(0, values.Count).Where(i => values[i] != i).DefaultIfEmpty(-1).First();
        if (misplaced < 0 && type.EnumUnderlyingType?.SpecialType is not (SpecialType.System_Int64 or SpecialType.System_UInt64))
        {
            return null;
        }

        if (misplaced >= 0 && type.GetAttributes().Any(a => string.Equals(a.AttributeClass?.ToDisplayString(), "System.FlagsAttribute", StringComparison.Ordinal)))
        {
            Report(SerializableTypeDiagnostics.EnumValues, $"{type.Name} is a [Flags] enum: an Avro enum holds one symbol, and a combination of flags has none. Use a member of a number type instead.", symbols[misplaced]);
        }

        return [.. symbols.Select((s, i) => new DeclaredEnumMember(CSharpNames.Identifier(s.Name), values.IndexOf(values[i]) != i))];
    }

    // --- Helpers ---

    private bool Define(string fullName, ISymbol symbol, ISymbol location)
    {
        if (_defined.TryGetValue(fullName, out var existing))
        {
            if (SymbolEqualityComparer.Default.Equals(existing, symbol))
            {
                Json.WriteStringValue(fullName);
                return false;
            }

            Report(SerializableTypeDiagnostics.NameCollision, $"The Avro name {fullName} is used by both {existing.ToDisplayString()} and {symbol.ToDisplayString()}; give one another name or namespace.", location);
            Json.WriteStringValue(fullName);
            return false;
        }

        _defined.Add(fullName, symbol);
        return true;
    }

    private void CheckName(string name, string? ns, ISymbol symbol)
    {
        if (!AvroNames.IsValidName(name.AsSpan()) || (ns is not null && !AvroNames.IsValidNamespace(ns.AsSpan())))
        {
            Report(SerializableTypeDiagnostics.InvalidName, $"'{(ns is null ? name : ns + "." + name)}' is not a valid Avro name; set another with the attribute's Name or Namespace.", symbol);
        }
    }

    private void WriteDoc(string? doc)
    {
        if (!string.IsNullOrWhiteSpace(doc))
        {
            Json.WriteString("doc", doc);
        }
    }

    private void WriteAliases(ISymbol symbol)
    {
        var aliases = symbol.GetAttributes().Where(a => Is(a, AliasAttribute)).Select(a => Constructor<string>(a)).OfType<string>().ToList();
        if (aliases.Count == 0)
        {
            return;
        }

        Json.WriteStartArray("aliases");
        foreach (var alias in aliases)
        {
            Json.WriteStringValue(alias);
        }

        Json.WriteEndArray();
    }

    /// <summary>The text of a symbol's XML <c>summary</c>, when the compilation has documentation comments.</summary>
    private string? Summary(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml(cancellationToken: _cancellationToken);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        try
        {
            var summary = XElement.Parse(xml).Element("summary")?.Value;
            return summary is null ? null : string.Join(" ", summary.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    // The namespace of the record being written, which a fixed type defined in it takes by default.
    private static string? CurrentNamespace(ISymbol member) =>
        member.ContainingType is { } type && type.GetAttributes().FirstOrDefault(a => Is(a, AttributeName)) is { } attribute
            ? Named<string>(attribute, "Namespace") ?? Namespace(type)
            : null;

    private static ITypeSymbol MemberType(ISymbol member) => member switch
    {
        IPropertySymbol property => property.Type,
        IFieldSymbol field => field.Type,
        _ => throw new InvalidOperationException("Not a property or field."),
    };

    private static string? Namespace(INamedTypeSymbol type) =>
        type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null;

    private static string ContainingTypes(INamedTypeSymbol type)
    {
        var names = new List<string>();
        for (var current = type.ContainingType; current is not null; current = current.ContainingType)
        {
            names.Insert(0, current.Name);
        }

        return names.Count == 0 ? string.Empty : string.Join(".", names) + ".";
    }

    // The type's name for generated code, within the types around it.
    private static string QualifiedName(INamedTypeSymbol type) =>
        type.ContainingType is null ? type.Name : QualifiedIdentifier(type.ContainingType) + "." + Identifier(type.Name);

    private static string QualifiedIdentifier(INamedTypeSymbol type) =>
        (type.ContainingType is null ? string.Empty : QualifiedIdentifier(type.ContainingType) + ".") + Identifier(type.Name);

    // The types around a nested type, outer ones first, as the declarations that the generated part goes in.
    private static List<string> Containers(INamedTypeSymbol type)
    {
        var containers = new List<string>();
        for (var current = type.ContainingType; current is not null; current = current.ContainingType)
        {
            var kind = current.TypeKind switch
            {
                TypeKind.Struct => current.IsRecord ? "record struct" : "struct",
                TypeKind.Interface => "interface",
                _ => current.IsRecord ? "record" : "class",
            };
            containers.Insert(0, $"partial {kind} {Identifier(current.Name)}");
        }

        return containers;
    }

    private static string Identifier(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static bool Is(AttributeData attribute, string fullName) =>
        string.Equals(attribute.AttributeClass?.ToDisplayString(), fullName, StringComparison.Ordinal);

    private static AttributeData? Attribute(ISymbol symbol, string fullName) => symbol.GetAttributes().FirstOrDefault(a => Is(a, fullName));

    private static T? Constructor<T>(AttributeData? attribute) =>
        attribute is { ConstructorArguments.Length: > 0 } && attribute.ConstructorArguments[0].Value is T value ? value : default;

    private static T? Named<T>(AttributeData? attribute, string name)
    {
        if (attribute is null)
        {
            return default;
        }

        foreach (var argument in attribute.NamedArguments)
        {
            if (string.Equals(argument.Key, name, StringComparison.Ordinal) && argument.Value.Value is { } value)
            {
                return value is T typed ? typed : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
            }
        }

        return default;
    }

    private static DiagnosticInfo At(string id, string message, ISymbol symbol) => DiagnosticInfo.At(id, message, symbol.Locations.FirstOrDefault());

    private void Report(string id, string message, ISymbol symbol) => _diagnostics.Add(At(id, message, symbol));

    /// <summary>A converter and its <c>IAvroConverter&lt;TValue, TAvro&gt;</c>, with the logical type of an assembly's one.</summary>
    private sealed class TypeConverter(INamedTypeSymbol converter, INamedTypeSymbol contract, string? logicalType)
    {
        public INamedTypeSymbol Converter { get; } = converter;

        public INamedTypeSymbol Contract { get; } = contract;

        public ITypeSymbol Value => Contract.TypeArguments[0];

        public ITypeSymbol Avro => Contract.TypeArguments[1];

        public string? LogicalType { get; } = logicalType;
    }

    private sealed class RecordInfo(INamedTypeSymbol type, string fullName)
    {
        public INamedTypeSymbol Type { get; } = type;

        public string FullName { get; } = fullName;

        /// <summary>Gets the member of each field, in field order; a flattened member's fields are its type's members.</summary>
        public List<ISymbol> Members { get; } = [];

        /// <summary>Gets the C# path to each field's member, as <c>Audit.CreatedBy</c> through a flattened member.</summary>
        public List<string> Paths { get; } = [];

        /// <summary>Gets the flattened members, outer ones first.</summary>
        public List<DeclaredFlattened> Flattened { get; } = [];
    }

    /// <summary>A member's mapping attributes, and whether each was used, so one that doesn't apply is reported.</summary>
    private sealed class MemberAttributes(ISymbol member)
    {
        public ISymbol Member { get; } = member;

        public AttributeData? Decimal { get; } = Attribute(member, DecimalAttribute);

        public AttributeData? Fixed { get; } = Attribute(member, FixedAttribute);

        public AttributeData? LogicalType { get; } = Attribute(member, LogicalTypeAttribute);

        public AttributeData? Entries { get; } = Attribute(member, EntriesAttribute);

        public bool DecimalUsed { get; set; }

        public bool FixedUsed { get; set; }

        public bool LogicalTypeUsed { get; set; }

        public bool EntriesUsed { get; set; }

        public void ReportUnused(SerializableTypeAnalyzer analyzer)
        {
            foreach (var (attribute, used, name) in new[] { (Decimal, DecimalUsed, "AvroDecimal"), (Fixed, FixedUsed, "AvroFixed"), (LogicalType, LogicalTypeUsed, "AvroLogicalType"), (Entries, EntriesUsed, "AvroEntries") })
            {
                if (attribute is not null && !used)
                {
                    analyzer.Report(SerializableTypeDiagnostics.MisappliedAttribute, $"[{name}] does not apply to {Member.Name}, a {MemberType(Member).ToDisplayString()}: remove it, or change the member's type.", Member);
                }
            }
        }
    }
}
