using System;

namespace AvroSharp.Generic;

/// <summary>Limits for <see cref="GenericDatumWriter"/> and <see cref="GenericDatumJsonWriter"/>, and the JSON writer's labels.</summary>
/// <seealso cref="GenericDatumJsonWriter"/>
public sealed class GenericDatumWriterOptions
{
    /// <summary>The default <see cref="MaxDepth"/>: 128.</summary>
    public const int DefaultMaxDepth = 128;

    /// <summary>Gets the default options.</summary>
    public static GenericDatumWriterOptions Default { get; } = new();

    /// <summary>
    /// Gets the deepest nesting of records allowed while writing one value, at least 1. A deeper value, including a
    /// record that contains itself, is rejected with <see cref="AvroException"/> instead of overflowing the stack. The
    /// default is <see cref="DefaultMaxDepth"/>.
    /// </summary>
    public int MaxDepth
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = DefaultMaxDepth;

    /// <summary>
    /// Gets whether <see cref="GenericDatumWriter"/> writes each array and map that has items as one block with its size
    /// in bytes (a negative count, then the size), as Apache Avro Java's <c>BlockingDirectBinaryEncoder</c> does, so
    /// that a reader whose schema leaves the field out skips it without decoding its items. Readers of every Avro
    /// implementation read it. It costs a copy of each array's and map's encoding while writing. The default is
    /// <see langword="false"/>: counts only. The JSON writer ignores it.
    /// </summary>
    public bool WriteBlockSizes { get; init; }

    /// <summary>
    /// Gets how <see cref="GenericDatumJsonWriter"/> labels the branch of a union value that has a named type. The
    /// default is <see cref="JsonUnionBranchNames.Full"/>, as the specification says. The binary writer ignores it.
    /// </summary>
    public JsonUnionBranchNames JsonUnionBranchNames
    {
        get;
        init
        {
            if (value is not (JsonUnionBranchNames.Full or JsonUnionBranchNames.Simple))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Not a JsonUnionBranchNames value.");
            }

            field = value;
        }
    }
}
