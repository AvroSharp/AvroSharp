using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.CommandLine;
using AvroSharp.CodeGen;
using AvroSharp.Schemas;

namespace AvroSharp.Tool;

/// <summary>The <c>gen</c> options that become <see cref="CodeGenOptions"/>, one for each of its settings.</summary>
internal sealed class GenOptions
{
    private const string Native = "native";
    private const string Extended = "extended";
    private const string Raw = "raw";
    private const string Pascal = "pascal";
    private const string Avro = "avro";

    private readonly Option<string?> _namespace = new("--namespace", "-n")
    {
        Description = "The C# namespace for types that have no Avro namespace. Without it they go in the global namespace.",
    };

    private readonly Option<string[]> _namespaceMap = new("--namespace-map", "-m")
    {
        Description = "avro.namespace:CSharp.Namespace: generate the types of an Avro namespace, and of the namespaces under it, in another C# namespace, as avrogen's --namespace does. The schema, and so the data, is unchanged. Repeat the option for several; the longest match wins.",
        Arity = ArgumentArity.OneOrMore,
    };

    private readonly Option<string[]> _typeOverrides = new("--type-override")
    {
        Description = "avro.full.Name=CSharp.Type: use an existing C# type for a record instead of generating it, such as a type generated in another project or marked [AvroSerializable]. Generated code calls its static Schema, Write and Read, and checks at run time that its schema has the record's canonical form. Repeat the option for several. Not with --apache-compatible.",
        Arity = ArgumentArity.OneOrMore,
    };

    private readonly Option<string[]> _converters = new("--logical-type-converter")
    {
        Description = "logical-type=Converter:ValueType[:struct][:from=Type]: generate every value of a logical type as ValueType, through Converter, a struct implementing IAvroConverter<ValueType, Type>. Add :struct when ValueType is a value type. Type defaults to the logical type's built-in .NET type, or its underlying type; from= picks the underlying one, such as from=long. Repeat the option for several. Not with --apache-compatible.",
        Arity = ArgumentArity.OneOrMore,
    };

    private readonly Option<string[]> _namedConverters = new("--converter")
    {
        Description = "Converter:ValueType[:struct][:from=Type]: a converter that schemas name with \"avrosharp.converter\": the values of that schema become ValueType, through Converter, a struct implementing IAvroConverter<ValueType, Type>. :struct and :from= as for --logical-type-converter. Repeat the option for several. Not with --apache-compatible.",
        Arity = ArgumentArity.OneOrMore,
    };

    private readonly Option<string> _logicalTypes = new("--logical-types")
    {
        Description = "native: .NET types for logical types (DateOnly, DateTimeOffset, Guid, decimal...). raw: their underlying Avro types. extended: native, and AvroDecimal, AvroDuration and AvroNanoTimestamp for the values .NET types can't hold (decimal above 28 digits, big-decimal, duration, *-nanos).",
        DefaultValueFactory = _ => Native,
    };

    private readonly Option<string?> _propertyNames = new("--property-names")
    {
        Description = "pascal: PascalCase properties. avro: the Avro field names as written, as Apache.Avro's avrogen does. Default: pascal, or avro with --apache-compatible.",
    };

    private readonly Option<bool> _apache = new("--apache-compatible")
    {
        Description = "Also make the types work with Apache.Avro's SpecificDatumWriter/Reader and with code written for avrogen classes. The project then needs Apache.Avro.",
    };

    private readonly Option<bool> _noNullable = new("--no-nullable")
    {
        Description = "No nullable reference type annotations, so the code compiles as C# 7.3 (the default for netstandard2.0 and .NET Framework projects). --language-version 7 implies it.",
    };

    private readonly Option<bool> _noDateOnly = new("--no-date-only")
    {
        Description = "For targets without DateOnly and TimeOnly (netstandard, .NET Framework): date becomes DateTime and time-* TimeSpan.",
    };

    private readonly Option<int> _languageVersion = new("--language-version")
    {
        Description = "The major C# version the code may use (7 or later). With 11 or later, .NET 8+ targets also get IAvroSerializable<T>.",
        DefaultValueFactory = _ => CodeGenOptions.Default.LanguageVersion,
    };

    private readonly Option<bool> _requiredMembers = new("--required-members")
    {
        Description = "Make record fields without a schema default 'required' members, on .NET 7 and later with C# 11 or later, so the compiler checks that new sets them.",
    };

    private readonly Option<bool> _writeBlockSizes = new("--write-block-sizes")
    {
        Description = "Write each array and map with its size in bytes, so readers whose schema leaves it out skip it without decoding it. Writing costs a copy of each array's encoding. Needs C# 8 or later.",
    };

    private readonly Option<string> _typeKind = new("--type-kind")
    {
        Description = "What records become: class (default), or record, a C# record class with value equality (C# 9 or later).",
        DefaultValueFactory = _ => "class",
    };

    private readonly Option<string> _accessibility = new("--accessibility")
    {
        Description = "The accessibility of the generated types: public (default) or internal.",
        DefaultValueFactory = _ => "public",
    };

    private readonly Option<bool> _unsealed = new("--unsealed")
    {
        Description = "Don't seal the generated records and fixed types, so they can be derived from.",
    };

    private readonly Option<string> _collectionType = new("--collection-type")
    {
        Description = "The C# type of Avro arrays: list (List<T>, default), array (T[]) or readonlylist (IReadOnlyList<T>). Not array or readonlylist with --apache-compatible.",
        DefaultValueFactory = _ => "list",
    };

    private readonly Option<string> _unionTypes = new("--union-types")
    {
        Description = "The C# type of unions with more than one branch besides null: object (default), struct (a struct generated in the record, with a case per branch) or union (that struct as a C# 15 union type, for .NET 11). --apache-compatible keeps object.",
        DefaultValueFactory = _ => "object",
    };

    public GenOptions()
    {
        AddEntryValidators();
        _typeKind.AcceptOnlyFromAmong("class", "record");
        _collectionType.AcceptOnlyFromAmong("list", "array", "readonlylist");
        _unionTypes.AcceptOnlyFromAmong("object", "struct", "union");
        _accessibility.AcceptOnlyFromAmong("public", "internal");
        _logicalTypes.AcceptOnlyFromAmong(Native, Raw, Extended);
        _propertyNames.AcceptOnlyFromAmong(Pascal, Avro);
        _languageVersion.Validators.Add(result =>
        {
            // A value that is not a number is reported by the parser; reading it here would throw.
            if (result.Tokens.Count > 0 && int.TryParse(result.Tokens[^1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) && version < 7)
            {
                result.AddError("--language-version must be 7 or later.");
            }
        });
    }

    public void AddTo(Command command)
    {
        foreach (var option in new Option[] { _namespace, _namespaceMap, _typeOverrides, _converters, _namedConverters, _logicalTypes, _propertyNames, _apache, _noNullable, _noDateOnly, _languageVersion, _requiredMembers, _typeKind, _accessibility, _unsealed, _collectionType, _unionTypes, _writeBlockSizes })
        {
            command.Options.Add(option);
        }

        command.Validators.Add(result =>
        {
            if (result.GetValue(_namespace) is { } ns && ns.Contains(':', StringComparison.Ordinal))
            {
                result.AddError("--namespace is the C# namespace for types without an Avro namespace; to map namespaces as avrogen's --namespace does, use --namespace-map avro.namespace:CSharp.Namespace.");
            }
            else if (result.GetValue(_namespace) is { } other && !IsNamespace(other))
            {
                // "My Models" or "1abc" gave exit code 0 and code that did not compile (#131).
                result.AddError($"--namespace '{other}' is not a C# namespace (names of letters, digits and underscores, separated by dots).");
            }

            // In a validator, an option not on the command line reads as null, not as its default.
            if (result.GetValue(_requiredMembers) && result.GetValue(_languageVersion) is > 0 and < 11)
            {
                result.AddError("--required-members needs --language-version 11 or later.");
            }

            if (result.GetValue(_writeBlockSizes) && result.GetValue(_languageVersion) is > 0 and < 8)
            {
                result.AddError("--write-block-sizes needs --language-version 8 or later.");
            }

            if (string.Equals(result.GetValue(_typeKind), "record", StringComparison.Ordinal) && result.GetValue(_languageVersion) is > 0 and < 9)
            {
                result.AddError("--type-kind record needs --language-version 9 or later.");
            }

            if (result.GetValue(_collectionType) is "array" or "readonlylist" && result.GetValue(_apache))
            {
                result.AddError("--collection-type array or readonlylist cannot be combined with --apache-compatible: Apache.Avro's readers put lists into the fields.");
            }

            if (result.GetValue(_converters) is { Length: > 0 } && result.GetValue(_apache))
            {
                result.AddError("--logical-type-converter cannot be combined with --apache-compatible: Apache.Avro's reader sets the properties to its own .NET types.");
            }

            if (result.GetValue(_namedConverters) is { Length: > 0 } && result.GetValue(_apache))
            {
                result.AddError("--converter cannot be combined with --apache-compatible: Apache.Avro's reader sets the properties to its own .NET types.");
            }

            if (result.GetValue(_typeOverrides) is { Length: > 0 } && result.GetValue(_apache))
            {
                result.AddError("--type-override cannot be combined with --apache-compatible: Apache.Avro creates the records it reads from the schema's full name.");
            }

            if (result.GetValue(_namespaceMap) is { Length: > 0 } && result.GetValue(_apache))
            {
                result.AddError("--namespace-map cannot be combined with --apache-compatible: Apache.Avro finds generated types by the schema's full name.");
            }
        });
    }

    // The checks of --converter and --logical-type-converter, entry by entry.
    private void AddConverterValidators()
    {
        _namedConverters.Validators.Add(result =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in result.Tokens)
            {
                if (ParseSpec(token.Value) is not { } converter)
                {
                    result.AddError($"--converter '{token.Value}' is not Converter:ValueType[:struct][:from=Type].");
                }
                else if (!seen.Add(converter.Converter))
                {
                    result.AddError($"--converter has {converter.Converter} more than once.");
                }
            }
        });
        _converters.Validators.Add(result =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in result.Tokens)
            {
                if (ParseConverter(token.Value) is not { } entry)
                {
                    result.AddError($"--logical-type-converter '{token.Value}' is not logical-type=Converter:ValueType[:struct][:from=Type].");
                }
                else if (!seen.Add(entry.Name))
                {
                    result.AddError($"--logical-type-converter has more than one converter for '{entry.Name}'.");
                }
            }
        });
    }

    // The checks of options that take avro=csharp or avro:csharp entries, entry by entry.
    private void AddEntryValidators()
    {
        AddConverterValidators();
        _typeOverrides.Validators.Add(result =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in result.Tokens)
            {
                var entry = SplitOverride(token.Value);
                if (!IsNamespace(entry.Avro) || !IsCSharpTypeName(entry.CSharp))
                {
                    result.AddError($"--type-override '{token.Value}' is not avro.full.Name=CSharp.Type (names separated by dots on both sides of the =, and no generic arguments).");
                }
                else if (!seen.Add(entry.Avro))
                {
                    result.AddError($"--type-override overrides '{entry.Avro}' more than once.");
                }
            }
        });
        _namespaceMap.Validators.Add(result =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in result.Tokens)
            {
                var mapping = SplitMapping(token.Value);
                if (!IsValidMapping(mapping))
                {
                    result.AddError($"--namespace-map '{token.Value}' is not avro.namespace:CSharp.Namespace (names separated by dots, on both sides of the colon).");
                }
                else if (!seen.Add(mapping.Avro))
                {
                    result.AddError($"--namespace-map maps '{mapping.Avro}' more than once.");
                }
            }
        });
    }

    public CodeGenOptions ToCodeGenOptions(ParseResult result) => new()
    {
        Namespace = result.GetValue(_namespace),
        NamespaceMap = NamespaceMap(result.GetValue(_namespaceMap)),
        TypeOverrides = TypeOverrides(result.GetValue(_typeOverrides)),
        LogicalTypeConverters = Converters(result.GetValue(_converters)),
        Converters = result.GetValue(_namedConverters) is { Length: > 0 } named ? [.. named.Select(ParseSpec).OfType<CodeGenConverter>()] : null,
        LogicalTypes = result.GetValue(_logicalTypes) switch
        {
            Raw => LogicalTypeMapping.Raw,
            Extended => LogicalTypeMapping.Extended,
            _ => LogicalTypeMapping.Native,
        },
        PropertyNames = result.GetValue(_propertyNames) switch
        {
            Pascal => PropertyNaming.PascalCase,
            Avro => PropertyNaming.Avro,
            _ => null,
        },
        ApacheCompatible = result.GetValue(_apache),
        NullableAnnotations = !result.GetValue(_noNullable) && result.GetValue(_languageVersion) >= 8,
        TargetHasDateOnly = !result.GetValue(_noDateOnly),
        LanguageVersion = result.GetValue(_languageVersion),
        RequiredMembers = result.GetValue(_requiredMembers),
        WriteBlockSizes = result.GetValue(_writeBlockSizes),
        TypeKind = string.Equals(result.GetValue(_typeKind), "record", StringComparison.Ordinal) ? CodeGenTypeKind.Record : CodeGenTypeKind.Class,
        Accessibility = string.Equals(result.GetValue(_accessibility), "internal", StringComparison.Ordinal) ? CodeGenAccessibility.Internal : CodeGenAccessibility.Public,
        SealedTypes = !result.GetValue(_unsealed),
        UnionTypes = result.GetValue(_unionTypes) switch
        {
            "struct" => CodeGenUnionType.Struct,
            "union" => CodeGenUnionType.Union,
            _ => CodeGenUnionType.Object,
        },
        CollectionType = result.GetValue(_collectionType) switch
        {
            "array" => CodeGenCollectionType.Array,
            "readonlylist" => CodeGenCollectionType.ReadOnlyList,
            _ => CodeGenCollectionType.List,
        },
    };

    private static Dictionary<string, string>? NamespaceMap(string[]? values)
    {
        if (values is not { Length: > 0 })
        {
            return null;
        }

        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (avro, csharp) in values.Select(SplitMapping).Where(IsValidMapping))
        {
            mapping[avro] = csharp;
        }

        return mapping;
    }

    private static Dictionary<string, CodeGenConverter>? Converters(string[]? values) =>
        values is { Length: > 0 }
            ? values.Select(ParseConverter).OfType<(string Name, CodeGenConverter Converter)>().ToDictionary(entry => entry.Name, entry => entry.Converter, StringComparer.Ordinal)
            : null;

    // logical-type=Converter:ValueType[:struct][:from=Type], or null when it isn't one.
    private static (string Name, CodeGenConverter Converter)? ParseConverter(string value)
    {
        var equals = value.IndexOf('=', StringComparison.Ordinal);
        if (equals <= 0)
        {
            return null;
        }

        var name = value[..equals].Trim();
        return name.Length == 0 || name.Any(char.IsWhiteSpace) || ParseSpec(value[(equals + 1)..]) is not { } converter ? null : (name, converter);
    }

    // Converter:ValueType[:struct][:from=Type], or null when it isn't one.
    private static CodeGenConverter? ParseSpec(string value)
    {
        var parts = value.Split(':').Select(part => part.Trim()).ToList();
        if (parts.Count < 2 || !IsCSharpTypeName(parts[0]) || !IsCSharpTypeName(parts[1]))
        {
            return null;
        }

        var isStruct = false;
        string? from = null;
        foreach (var flag in parts.Skip(2))
        {
            if (string.Equals(flag, "struct", StringComparison.Ordinal) && !isStruct)
            {
                isStruct = true;
            }
            else if (flag.StartsWith("from=", StringComparison.Ordinal) && from is null && IsTypeKeywordOrName(flag["from=".Length..]))
            {
                from = flag["from=".Length..];
            }
            else
            {
                return null;
            }
        }

        return new CodeGenConverter(parts[0], parts[1]) { ValueTypeIsStruct = isStruct, AvroType = from };
    }

    // A C# type for from=: a type name, or byte[].
    private static bool IsTypeKeywordOrName(string text) => string.Equals(text, "byte[]", StringComparison.Ordinal) || IsCSharpTypeName(text);

    private static Dictionary<string, string>? TypeOverrides(string[]? values) =>
        values is { Length: > 0 } ? values.Select(SplitOverride).ToDictionary(entry => entry.Avro, entry => entry.CSharp, StringComparer.Ordinal) : null;

    // avro.full.Name=CSharp.Type, trimmed; both empty without an equals sign.
    private static (string Avro, string CSharp) SplitOverride(string value)
    {
        var equals = value.IndexOf('=', StringComparison.Ordinal);
        return equals < 0 ? (string.Empty, string.Empty) : (value[..equals].Trim(), value[(equals + 1)..].Trim());
    }

    // avro.namespace:CSharp.Namespace, trimmed; both empty without a colon.
    private static (string Avro, string CSharp) SplitMapping(string value)
    {
        var colon = value.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? (string.Empty, string.Empty) : (value[..colon].Trim(), value[(colon + 1)..].Trim());
    }

    private static bool IsValidMapping((string Avro, string CSharp) mapping) => IsNamespace(mapping.Avro) && IsNamespace(mapping.CSharp);

    // A C# type's full name, optionally after global::, with no generic arguments, as CodeGenOptions.TypeOverrides takes it.
    private static bool IsCSharpTypeName(string text)
    {
        var name = text.StartsWith("global::", StringComparison.Ordinal) ? text["global::".Length..] : text;
        return name.Split('.').All(part => part.Length > 0 && (part[0] == '_' || char.IsLetter(part[0])) && part.All(c => c == '_' || char.IsLetterOrDigit(c)));
    }

    private static bool IsNamespace(string text) => text.Length > 0 && text.Split('.').All(part => AvroNames.IsValidName(part));
}