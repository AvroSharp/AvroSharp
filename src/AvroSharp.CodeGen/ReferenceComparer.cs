using System.Collections.Generic;

namespace AvroSharp.CodeGen;

/// <summary>Compares by reference: schemas compare by value, but two fields' equal unions are mapped each on its own.</summary>
/// <typeparam name="T">The compared type.</typeparam>
internal sealed class ReferenceComparer<T> : IEqualityComparer<T>
    where T : class
{
    public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

    public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
}
