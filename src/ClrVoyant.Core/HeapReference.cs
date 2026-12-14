namespace ClrVoyant.Core;

/// <summary>What a heap-backed variablesReference expands into (ADR-0014).</summary>
public enum HeapReferenceKind
{
    /// <summary>A Task: an async method's <c>this</c>, parameters and hoisted locals when it is
    /// an async state machine, otherwise the Task object's fields.</summary>
    Task,
    /// <summary>An object: its fields, or an array's elements.</summary>
    Object,
    /// <summary>A struct stored inside an object, an array or another struct: its fields.</summary>
    Struct,
}

/// <summary>Something on the heap of a stopped target whose children get_variables can list.
/// <paramref name="Address"/> is the object's address, or for <see cref="HeapReferenceKind.Struct"/>
/// the address of the struct's data, whose type is given by <paramref name="MethodTable"/>. Like any
/// address, it means this only at the stop it was read at.</summary>
public readonly record struct HeapReference(HeapReferenceKind Kind, ulong Address, ulong MethodTable = 0);

/// <summary>One child read from the heap: a variable in the making. <paramref name="Children"/> is
/// what it expands into, null when it has nothing to expand.</summary>
public sealed record HeapChild(string Name, string Value, string Type, string? Address, HeapReference? Children);

/// <summary>Reads the children of a <see cref="HeapReference"/> from the heap of a stopped process,
/// without running code in it. Implemented over ClrMD by the Inspection layer; the session issues
/// and resolves the references.</summary>
public interface IHeapReader
{
    /// <summary>One window of the children of <paramref name="parent"/>, read at stop
    /// <paramref name="stopId"/> of process <paramref name="pid"/>. The total is exact.</summary>
    Page<HeapChild> ReadChildren(int pid, long stopId, HeapReference parent, int offset, int max, CancellationToken ct = default);
}
