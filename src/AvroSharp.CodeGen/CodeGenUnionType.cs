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
}
