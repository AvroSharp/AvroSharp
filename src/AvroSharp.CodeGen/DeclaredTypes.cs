using System.Collections.Generic;
using AvroSharp.Schemas;

namespace AvroSharp.CodeGen;

/// <summary>
/// A record whose C# type the user declared (the attribute-driven generator's <c>[AvroSerializable]</c>): the
/// generator adds its schema and serializers to the <see langword="partial"/> type, and declares no properties.
/// </summary>
/// <param name="Schema">The record's schema, built from the type.</param>
/// <param name="Namespace">The C# namespace, or <see langword="null"/> for the global namespace.</param>
/// <param name="Name">The C# type's name, within the types it is nested in: <c>Outer.Order</c>.</param>
/// <param name="IsRecordClass">Whether the type is a <c>record class</c>, which its partial declaration must say.</param>
/// <param name="Members">The C# member of each field, in field order, as identifiers.</param>
/// <param name="DeclaresConstructors">
/// Whether the type declares constructors. When it doesn't, the generator declares the public parameterless one the
/// compiler would have added, which the readers' own constructor would otherwise take away.
/// </param>
/// <param name="Flattened">
/// The members whose fields are flattened into the record (#270), outer ones first; <see cref="Members"/> reach their
/// fields through them, as <c>Audit.CreatedBy</c>.
/// </param>
/// <param name="Creation">
/// How to create a value whose members can't all be assigned later (#305), or <see langword="null"/> when they can:
/// readers then create the value first and assign each member as they read it.
/// </param>
/// <param name="RequiredMembers">Whether the type has <c>required</c> members, and the target the attribute with which the readers' constructor says it sets them.</param>
/// <param name="IsStruct">Whether the type is a struct or a record struct; it then has a <paramref name="Creation"/>.</param>
/// <param name="Containers">The declarations of the types it is nested in, outer ones first, as <c>partial class Outer</c>.</param>
internal sealed record DeclaredRecord(RecordSchema Schema, string? Namespace, string Name, bool IsRecordClass, IReadOnlyList<string> Members, bool DeclaresConstructors, IReadOnlyList<DeclaredFlattened>? Flattened = null, DeclaredCreation? Creation = null, bool RequiredMembers = false, IReadOnlyList<string>? Containers = null, bool IsStruct = false);

/// <summary>What the declared members' types say that their schemas don't.</summary>
/// <param name="Unions">The C# type of each union that a member gives a base class of its branches (#270).</param>
/// <param name="Collections">The arrays that are not a <c>List&lt;T&gt;</c>, and the maps that are an <c>IReadOnlyDictionary</c> (<see cref="CodeGenCollectionType.ReadOnlyList"/>) (#305).</param>
/// <param name="Entries">The arrays of key and value records that are dictionaries (#308).</param>
internal sealed record DeclaredMemberTypes(IReadOnlyDictionary<UnionSchema, string> Unions, IReadOnlyDictionary<AvroSchema, CodeGenCollectionType> Collections, IReadOnlyCollection<AvroSchema> Entries);

/// <summary>A member whose type's fields are flattened into a <see cref="DeclaredRecord"/>.</summary>
/// <param name="Path">The member, from the record, as <c>Audit</c> or <c>Audit.Inner</c>.</param>
/// <param name="Type">The member's C# type, which has an accessible parameterless constructor.</param>
internal sealed record DeclaredFlattened(string Path, string Type);

/// <summary>
/// A type with a primary constructor or <c>init</c>-only members: readers read the fields into a struct of their own
/// and create the value from it at the end.
/// </summary>
/// <param name="HasPrimaryConstructor">Whether values are created with the primary constructor, instead of the readers' own one.</param>
/// <param name="Members">The members that hold the fields; a flattened member once, for all of its fields.</param>
internal sealed record DeclaredCreation(bool HasPrimaryConstructor, IReadOnlyList<DeclaredMember> Members);

/// <summary>A member of a type in <see cref="DeclaredCreation"/>.</summary>
/// <param name="Name">The member, as an identifier.</param>
/// <param name="Type">Its C# type, with its nullable annotation.</param>
/// <param name="Parameter">The primary constructor's parameter that sets it, as an identifier, or <see langword="null"/> when an object initializer does.</param>
/// <param name="Assignable">Whether it can also be assigned later, as <c>Put</c> does.</param>
internal sealed record DeclaredMember(string Name, string Type, string? Parameter, bool Assignable);

/// <summary>A C# enum the user declared, which a <see cref="DeclaredRecord"/> uses for an Avro enum.</summary>
/// <param name="AvroFullName">The Avro enum's full name.</param>
/// <param name="Namespace">The C# namespace, or <see langword="null"/>.</param>
/// <param name="Name">The C# enum's name.</param>
/// <param name="Members">
/// Its members in the order of the symbols, when a member's value isn't its symbol's position (#305); otherwise
/// <see langword="null"/>, and values are written and read as their numbers.
/// </param>
internal sealed record DeclaredEnum(string AvroFullName, string? Namespace, string Name, IReadOnlyList<DeclaredEnumMember>? Members = null);

/// <summary>A member of a <see cref="DeclaredEnum"/>.</summary>
/// <param name="Name">The member, as an identifier.</param>
/// <param name="IsDuplicate">Whether an earlier member has its value, which is then written as that member's symbol.</param>
internal sealed record DeclaredEnumMember(string Name, bool IsDuplicate);
