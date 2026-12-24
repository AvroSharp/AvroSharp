using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AvroSharp.Schemas;

namespace AvroSharp.CodeGen;

/// <summary>One branch of a union struct, other than <c>null</c>.</summary>
/// <param name="Index">The branch's index in the union.</param>
/// <param name="Name">The case's name: <c>Is{Name}</c>, <c>As{Name}</c>, <c>TryGet{Name}</c> and <c>From{Name}</c>.</param>
/// <param name="Type">The C# type of the branch's values.</param>
/// <param name="IsValueType">Whether that type is a value type, kept in a field of its own.</param>
/// <param name="Implicit">Whether the struct converts from the type implicitly: not from an interface, nor from a converter's type, which may be one.</param>
internal sealed record UnionCase(int Index, string Name, string Type, bool IsValueType, bool Implicit)
{
    /// <summary>Gets the case's parameter name in <c>Match</c> and <c>Switch</c>.</summary>
    public string Parameter => CSharpNames.Identifier(char.ToLowerInvariant(Name[0]) + Name[1..]);

    /// <summary>Gets the struct field that holds a value-type branch's value.</summary>
    public string Field => "_value" + Index.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A union generated as a <c>readonly struct</c> in its record (<see cref="CodeGenUnionType.Struct"/>, #14).</summary>
/// <param name="Name">The struct's name in its record.</param>
/// <param name="Type">Its full C# name.</param>
/// <param name="Schema">The union.</param>
/// <param name="Field">Where the union is, for documentation: <c>Record.field</c>, and the items or values it is in.</param>
/// <param name="NullIndex">The index of the <c>null</c> branch, or -1.</param>
/// <param name="Cases">The other branches.</param>
internal sealed record UnionStruct(string Name, string Type, UnionSchema Schema, string Field, int NullIndex, IReadOnlyList<UnionCase> Cases)
{
    /// <summary>The <c>_index</c> of a case: 0 is <c>null</c>, or no value when the union has no <c>null</c>.</summary>
    public static string Tag(UnionCase union) => (union.Index + 1).ToString(CultureInfo.InvariantCulture);
}

/// <summary>The union structs of one run of the generator, which every <see cref="TypeMapper"/> of the run shares.</summary>
internal sealed class UnionRegistry
{
    /// <summary>Gets the structs by union, by reference: two fields may have equal unions, each with its own struct.</summary>
    public Dictionary<UnionSchema, UnionStruct> Structs { get; } = new(new ReferenceComparer<UnionSchema>());

    /// <summary>Gets the structs of each record whose unions were registered.</summary>
    public Dictionary<RecordSchema, IReadOnlyList<UnionStruct>> ByRecord { get; } = new(new ReferenceComparer<RecordSchema>());
}

/// <summary>Emits union structs.</summary>
internal static class UnionStructEmitter
{
    private const string Equality = "global::System.Collections.Generic.EqualityComparer";

    /// <summary>Emits a record's union structs, nested in it.</summary>
    public static void EmitAll(CodeWriter w, IReadOnlyList<UnionStruct> unions, TypeMapper types)
    {
        foreach (var union in unions)
        {
            Emit(w, union, types);
        }
    }

    /// <summary>Emits a union's struct, nested in its record.</summary>
    public static void Emit(CodeWriter w, UnionStruct union, TypeMapper types)
    {
        var name = union.Name;
        var obj = types.Nullable("object");
        w.Line();
        var branches = union.Schema.Branches.Select((branch, i) => i == union.NullIndex ? "null" : union.Cases.First(c => c.Index == i).Name);
        w.Line($"/// <summary>The union of <c>{CSharpNames.Xml(union.Field)}</c>: {CSharpNames.Xml(string.Join(", ", branches))}. A value of one branch, without boxing.</summary>");
        if (types.LanguageUnions)
        {
            w.Line("[global::System.Runtime.CompilerServices.Union]");
        }

        w.Line($"public readonly struct {name} : global::System.IEquatable<{name}>");
        w.Open();
        w.Line("// 0: null (or no value, when the union has no null); otherwise the branch's index + 1.");
        w.Line("private readonly int _index;");
        w.Line($"private readonly {obj} _reference;");
        foreach (var value in union.Cases.Where(c => c.IsValueType))
        {
            w.Line($"private readonly {value.Type} {value.Field};");
        }

        EmitConstructors(w, union);
        if (types.LanguageUnions)
        {
            EmitLanguageUnion(w, union, types);
        }

        EmitState(w, union, types);
        foreach (var each in union.Cases)
        {
            EmitCase(w, union, each, types);
        }

        EmitMatch(w, union, types);
        EmitEquality(w, union, types);
        EmitFromValue(w, union, types);
        w.Close();
    }

    private static void EmitConstructors(CodeWriter w, UnionStruct union)
    {
        var name = union.Name;
        w.Line();
        w.Open($"private {name}(int index, object reference)");
        w.Line("_index = index;");
        w.Line("_reference = reference;");
        foreach (var value in union.Cases.Where(c => c.IsValueType))
        {
            w.Line($"{value.Field} = default;");
        }

        w.Close();
        foreach (var each in union.Cases.Where(c => c.IsValueType))
        {
            w.Line();
            w.Open($"private {name}(int index, {each.Type} value)");
            w.Line("_index = index;");
            w.Line("_reference = null;");
            foreach (var value in union.Cases.Where(c => c.IsValueType))
            {
                w.Line($"{value.Field} = {(value == each ? "value" : "default")};");
            }

            w.Close();
        }
    }

    // What C# 15 looks for in a [Union] type: a constructor per case, which makes its parameter's type a case, and
    // HasValue and TryGetValue, which patterns use instead of Value so that nothing is boxed. With a null branch the
    // parameters are nullable: that is how the compiler knows that a switch must cover null.
    private static void EmitLanguageUnion(CodeWriter w, UnionStruct union, TypeMapper types)
    {
        var nullable = union.NullIndex >= 0;
        foreach (var each in union.Cases)
        {
            var from = $"From{each.Name}(value{(nullable && each.IsValueType ? ".Value" : string.Empty)})";
            w.Line();
            w.Line($"/// <summary>Creates a value of the {CSharpNames.Xml(each.Name)} branch{(nullable ? ", or <c>null</c>" : string.Empty)}.</summary>");
            var type = !nullable ? each.Type : each.IsValueType ? each.Type + "?" : types.Nullable(each.Type);
            w.Line($"public {union.Name}({type} value) => this = {(nullable ? $"value == null ? default({union.Name}) : {from}" : from)};");
        }

        w.Line();
        w.Line($"/// <summary>Gets whether there is a value{(nullable ? " other than <c>null</c>" : string.Empty)}.</summary>");
        w.Line("public bool HasValue => _index != 0;");

        // A branch named Value has this method already, as its TryGet{Name}.
        foreach (var each in union.Cases.Where(c => !string.Equals(c.Name, "Value", System.StringComparison.Ordinal)))
        {
            w.Line();
            w.Line($"/// <summary>Gets the value of the {CSharpNames.Xml(each.Name)} branch, if it is of that branch, as pattern matching does.</summary>");
            w.Line($"public bool TryGetValue(out {each.Type} value) => TryGet{each.Name}(out value);");
        }
    }

    private static void EmitState(CodeWriter w, UnionStruct union, TypeMapper types)
    {
        var name = union.Name;
        if (union.NullIndex >= 0)
        {
            w.Line();
            w.Line("/// <summary>Gets the union's <c>null</c>, which <see langword=\"default\"/> also is.</summary>");
            w.Line($"public static {name} Null => default({name});");
            w.Line();
            w.Line("/// <summary>Gets whether the value is <c>null</c>.</summary>");
            w.Line("public bool IsNull => _index == 0;");
        }

        w.Line();
        w.Line(union.NullIndex >= 0
            ? "/// <summary>Gets the index in the union of the value's branch.</summary>"
            : "/// <summary>Gets the index in the union of the value's branch, or -1 when there is no value (<see langword=\"default\"/>), which can't be written.</summary>");
        w.Line($"public int Index => _index == 0 ? {Int(union.NullIndex)} : _index - 1;");
        w.Line();
        w.Line("/// <summary>Gets the value, boxed, or <see langword=\"null\"/>.</summary>");
        w.Line($"public {types.Nullable("object")} Value");
        w.Open();
        w.Open("get");
        w.Open("switch (_index)");
        foreach (var value in union.Cases.Where(c => c.IsValueType))
        {
            w.Line($"case {UnionStruct.Tag(value)}:");
            w.Line($"    return {value.Field};");
        }

        w.Line("default:");
        w.Line("    return _reference;");
        w.Close();
        w.Close();
        w.Close();
        w.Line();
        w.Line("// The branch the value is of, for errors.");
        w.Open("private string Branch()");
        w.Open("switch (_index)");
        foreach (var each in union.Cases)
        {
            w.Line($"case {UnionStruct.Tag(each)}:");
            w.Line($"    return {CSharpNames.Literal(each.Name)};");
        }

        w.Line("default:");
        w.Line($"    return {CSharpNames.Literal(union.NullIndex >= 0 ? "null" : "no value")};");
        w.Close();
        w.Close();
    }

    private static void EmitCase(CodeWriter w, UnionStruct union, UnionCase each, TypeMapper types)
    {
        var name = union.Name;
        var tag = UnionStruct.Tag(each);
        var get = each.IsValueType ? each.Field : $"({each.Type})_reference{types.NullForgiving}";
        w.Line();
        w.Line($"/// <summary>Gets whether the value is of the {CSharpNames.Xml(each.Name)} branch.</summary>");
        w.Line($"public bool Is{each.Name} => _index == {tag};");
        w.Line();
        w.Line($"/// <summary>Gets the value of the {CSharpNames.Xml(each.Name)} branch.</summary>");
        w.Line("/// <exception cref=\"global::System.InvalidOperationException\">The value is of another branch.</exception>");
        w.Line($"public {each.Type} As{each.Name} => _index == {tag} ? {get} : throw new global::System.InvalidOperationException(\"The union holds \" + Branch() + \", not {each.Name}.\");");
        w.Line();
        w.Line($"/// <summary>Gets the value of the {CSharpNames.Xml(each.Name)} branch, if it is of that branch.</summary>");
        w.Open($"public bool TryGet{each.Name}(out {each.Type} value)");
        w.Open($"if (_index == {tag})");
        w.Line($"value = {get};");
        w.Line("return true;");
        w.Close();
        w.Line();
        w.Line($"value = default{(each.IsValueType ? string.Empty : types.NullForgiving)};");
        w.Line("return false;");
        w.Close();
        w.Line();
        w.Line($"/// <summary>Creates a value of the {CSharpNames.Xml(each.Name)} branch.</summary>");
        if (!each.IsValueType)
        {
            w.Line("/// <exception cref=\"global::System.ArgumentNullException\"><paramref name=\"value\"/> is <see langword=\"null\"/>.</exception>");
        }

        w.Line(each.IsValueType
            ? $"public static {name} From{each.Name}({each.Type} value) => new {name}({tag}, value);"
            : $"public static {name} From{each.Name}({each.Type} value) => new {name}({tag}, (object)value ?? throw new global::System.ArgumentNullException(\"value\"));");
        if (each.Implicit)
        {
            w.Line();
            w.Line($"/// <summary>Creates a value of the {CSharpNames.Xml(each.Name)} branch.</summary>");
            w.Line($"public static implicit operator {name}({each.Type} value) => From{each.Name}(value);");
        }
    }

    private static void EmitMatch(CodeWriter w, UnionStruct union, TypeMapper types)
    {
        var parameters = new List<(string Func, string Action, string Name)>();
        for (var i = 0; i < union.Schema.Branches.Count; i++)
        {
            if (i == union.NullIndex)
            {
                parameters.Add(("global::System.Func<TResult>", "global::System.Action", "@null"));
            }
            else
            {
                var each = union.Cases.First(c => c.Index == i);
                parameters.Add(($"global::System.Func<{each.Type}, TResult>", $"global::System.Action<{each.Type}>", each.Parameter));
            }
        }

        w.Line();
        w.Line("/// <summary>Calls the function of the value's branch.</summary>");
        w.Line("/// <exception cref=\"global::System.InvalidOperationException\">The union has no value.</exception>");
        w.Open($"public TResult Match<TResult>({string.Join(", ", parameters.Select(p => p.Func + " " + p.Name))})");
        EmitDispatch(w, union, types, "return ", string.Empty);
        w.Close();
        w.Line();
        w.Line("/// <summary>Calls the action of the value's branch.</summary>");
        w.Line("/// <exception cref=\"global::System.InvalidOperationException\">The union has no value.</exception>");
        w.Open($"public void Switch({string.Join(", ", parameters.Select(p => p.Action + " " + p.Name))})");
        EmitDispatch(w, union, types, string.Empty, "    return;");
        w.Close();
    }

    private static void EmitDispatch(CodeWriter w, UnionStruct union, TypeMapper types, string result, string end)
    {
        w.Open("switch (_index)");
        if (union.NullIndex >= 0)
        {
            w.Line("case 0:");
            w.Line($"    {result}@null();");
            if (end.Length > 0)
            {
                w.Line(end);
            }
        }

        foreach (var each in union.Cases)
        {
            w.Line($"case {UnionStruct.Tag(each)}:");
            w.Line($"    {result}{each.Parameter}({(each.IsValueType ? each.Field : $"({each.Type})_reference{types.NullForgiving}")});");
            if (end.Length > 0)
            {
                w.Line(end);
            }
        }

        w.Line("default:");
        w.Line("    throw new global::System.InvalidOperationException(\"The union has no value.\");");
        w.Close();
    }

    private static void EmitEquality(CodeWriter w, UnionStruct union, TypeMapper types)
    {
        var name = union.Name;
        var values = union.Cases.Where(c => c.IsValueType).ToList();
        w.Line();
        w.Line("/// <summary>Gets whether two values are of the same branch and equal, as <see cref=\"global::System.Collections.Generic.EqualityComparer{T}.Default\"/> compares them.</summary>");
        w.Line($"public bool Equals({name} other) => _index == other._index && object.Equals(_reference, other._reference){string.Concat(values.Select(v => $" && {Equality}<{v.Type}>.Default.Equals({v.Field}, other.{v.Field})"))};");
        w.Line();
        w.Line("/// <inheritdoc/>");
        w.Line($"public override bool Equals({types.Nullable("object")} obj) => obj is {name} other && Equals(other);");
        w.Line();
        w.Line("/// <inheritdoc/>");
        w.Open("public override int GetHashCode()");
        w.Line("var hash = _index;");
        w.Line("hash = unchecked((hash * 397) ^ (_reference == null ? 0 : _reference.GetHashCode()));");
        foreach (var value in values)
        {
            w.Line($"hash = unchecked((hash * 397) ^ {Equality}<{value.Type}>.Default.GetHashCode({value.Field}));");
        }

        w.Line("return hash;");
        w.Close();
        w.Line();
        w.Line("/// <summary>Gets the value's text, or an empty string for <c>null</c>.</summary>");
        w.Line("public override string ToString() => Value?.ToString() ?? string.Empty;");
        w.Line();
        w.Line("/// <summary>Gets whether two values are equal.</summary>");
        w.Line($"public static bool operator ==({name} left, {name} right) => left.Equals(right);");
        w.Line();
        w.Line("/// <summary>Gets whether two values differ.</summary>");
        w.Line($"public static bool operator !=({name} left, {name} right) => !left.Equals(right);");
    }

    private static void EmitFromValue(CodeWriter w, UnionStruct union, TypeMapper types)
    {
        var name = union.Name;
        w.Line();
        w.Line("/// <summary>Gets the union value of a branch's value, as <c>Put</c> takes it: the value's type chooses the branch.</summary>");
        w.Open($"public static bool TryFromValue({types.Nullable("object")} value, out {name} union)");
        w.Open("switch (value)");
        w.Line("case null:");
        w.Line("    union = default;");
        w.Line($"    return {(union.NullIndex >= 0 ? "true" : "false")};");
        w.Line($"case {name} same:");
        w.Line("    union = same;");
        w.Line("    return true;");
        foreach (var each in union.Cases)
        {
            w.Line($"case {each.Type} value{Int(each.Index)}:");
            w.Line($"    union = new {name}({UnionStruct.Tag(each)}, {(each.IsValueType ? string.Empty : "(object)")}value{Int(each.Index)});");
            w.Line("    return true;");
        }

        w.Line("default:");
        w.Line("    union = default;");
        w.Line("    return false;");
        w.Close();
        w.Close();
    }

    private static string Int(int value) => value.ToString(CultureInfo.InvariantCulture);
}
