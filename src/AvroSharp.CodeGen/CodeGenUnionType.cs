namespace AvroSharp.CodeGen;

/// <summary>The C# type of unions with more than one branch besides <c>null</c> (<see cref="CodeGenOptions.UnionTypes"/>).</summary>
public enum CodeGenUnionType
{
    /// <summary><c>object?</c>: the value of any branch, boxed; its branch is found from its type when it is written.</summary>
    Object,

    /// <summary>
    /// A <c>readonly struct</c> generated in the record for each such union, with a case for each branch, so values
    /// are neither boxed nor allocated, and only a branch's values can be set. New in 1.3.0.
    /// </summary>
    Struct,

    /// <summary>
    /// The struct of <see cref="Struct"/> as a C# 15 union type (<c>[Union]</c>): <c>switch</c> matches the branches'
    /// types, must cover them all, and doesn't box. Needs C# 15 for that, and .NET 11, or the project's own
    /// <c>System.Runtime.CompilerServices.UnionAttribute</c>. New in 1.4.0.
    /// </summary>
    Union,
}
