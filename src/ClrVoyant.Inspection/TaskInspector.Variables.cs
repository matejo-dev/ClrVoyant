using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClrVoyant.Core;
using Microsoft.Diagnostics.Runtime;

namespace ClrVoyant.Inspection;

// Heap-backed variables (ADR-0014): the children of a Task, an object or a struct, read from the
// same per-stop snapshot as the async tools. Nothing here runs code in the target: values are
// formatted from memory, and properties are not listed, since showing one means calling its getter.
public sealed partial class TaskInspector
{
    /// <summary>Strings longer than this are cut, and the value says so.</summary>
    internal const int MaxStringLength = 1024;

    /// <summary>Shown instead of a value that could not be read from memory.</summary>
    internal const string Unreadable = "<unreadable>";

    public Page<HeapChild> ReadChildren(int pid, long stopId, HeapReference parent, int offset, int max, CancellationToken ct = default)
    {
        Paging.Validate(offset, max);
        return Read(pid, stopId, ct, runtime => ChildrenOf(runtime, parent, offset, max, ct));
    }

    static Page<HeapChild> ChildrenOf(ClrRuntime runtime, HeapReference parent, int offset, int max, CancellationToken ct)
    {
        var heap = runtime.Heap;
        switch (parent.Kind)
        {
            case HeapReferenceKind.Task:
            {
                var task = ObjectAt(heap, parent.Address);
                return IsStateMachineBox(task.Type) && TryGetStateMachine(task, out var sm)
                    ? Window(AsyncLocals(runtime, sm), offset, max, ct)
                    : Window(Fields(runtime, task.Address, task.Type!, interior: false), offset, max, ct);
            }
            case HeapReferenceKind.Object:
            {
                var obj = ObjectAt(heap, parent.Address);
                return obj.IsArray
                    ? Elements(runtime, obj, offset, max, ct)
                    : Window(Fields(runtime, obj.Address, obj.Type!, interior: false), offset, max, ct);
            }
            case HeapReferenceKind.Struct:
            {
                var type = heap.GetTypeByMethodTable(parent.MethodTable)
                    ?? throw new InvalidOperationException($"The type of the struct at 0x{parent.Address:x} cannot be read at this stop.");
                return Window(Fields(runtime, parent.Address, type, interior: true), offset, max, ct);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(parent), parent.Kind, "Unknown heap reference kind.");
        }
    }

    static ClrObject ObjectAt(ClrHeap heap, ulong address)
    {
        var obj = heap.GetObject(address);
        return obj.Type is not null
            ? obj
            : throw new InvalidOperationException($"There is no readable object at 0x{address:x} at this stop.");
    }

    static Page<HeapChild> Window(IEnumerable<Func<HeapChild>> children, int offset, int max, CancellationToken ct)
    {
        var page = new PageBuilder<HeapChild>(offset, max);
        foreach (var child in children)
        {
            ct.ThrowIfCancellationRequested();
            page.Add(child);
        }
        return page.Build();
    }

    // The instance fields of an object or struct, as stored, under their metadata names.
    static IEnumerable<Func<HeapChild>> Fields(ClrRuntime runtime, ulong container, ClrType type, bool interior)
    {
        foreach (var f in type.Fields)
        {
            var field = f;
            string name = field.Name ?? "?";
            yield return () => FieldChild(runtime, name, field, container, interior);
        }
    }

    // An async method's state machine, shown as its frame would be: `this`, the parameters and the
    // hoisted locals under their source names. The compiler's bookkeeping is left out: the async
    // tools already report what it means (state, awaiter, builder, spilled temporaries).
    static IEnumerable<Func<HeapChild>> AsyncLocals(ClrRuntime runtime, StateMachineView sm)
    {
        var fields = sm.Type!.Fields;
        foreach (var f in fields.Where(f => f.Name == ThisField))
            yield return () => FieldChild(runtime, "this", f, sm.Address, sm.Interior);
        foreach (var f in fields)
        {
            if (f.Name is not { } raw || raw == ThisField || IsBookkeeping(raw)) continue;
            var field = f;
            string name = SourceName(raw);
            yield return () => FieldChild(runtime, name, field, sm.Address, sm.Interior);
        }
    }

    const string ThisField = "<>4__this";
    static readonly Regex HoistedLocal = new(@"^<(?<name>[^<>]+)>5__\d+$", RegexOptions.Compiled);
    static readonly Regex Bookkeeping = new(@"^<>(1__state|t__builder|u__\d+|s__\d+|7__wrap\d+)$", RegexOptions.Compiled);

    /// <summary>Whether an async state machine's field is compiler bookkeeping rather than a value
    /// of the method (its state, builder, awaiters, spilled temporaries).</summary>
    internal static bool IsBookkeeping(string field) => Bookkeeping.IsMatch(field);

    /// <summary>The source name of an async state machine's field: <c>this</c> for <c>&lt;&gt;4__this</c>,
    /// <c>x</c> for a hoisted local <c>&lt;x&gt;5__N</c>; anything else (a parameter, a field whose name
    /// does not parse) keeps its metadata name.</summary>
    internal static string SourceName(string field)
    {
        if (field == ThisField) return "this";
        var m = HoistedLocal.Match(field);
        return m.Success ? m.Groups["name"].Value : field;
    }

    static HeapChild FieldChild(ClrRuntime runtime, string name, ClrInstanceField field, ulong container, bool interior)
    {
        try
        {
            ulong slot = field.GetAddress(container, interior);
            return SlotChild(runtime, name, field.Type, field.ElementType, field.IsObjectReference, slot);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new HeapChild(name, Unreadable, DeclaredName(field.Type) ?? "?", null, null);
        }
    }

    // An array's elements, by index. Only the window is read, so a huge array costs one window.
    static Page<HeapChild> Elements(ClrRuntime runtime, ClrObject array, int offset, int max, CancellationToken ct)
    {
        var arr = array.AsArray();
        var type = array.Type!;
        var component = type.ComponentType;
        int length = arr.Length;
        var items = new List<HeapChild>();
        for (int i = offset; i < length && items.Count < max; i++)
        {
            ct.ThrowIfCancellationRequested();
            string name = $"[{i}]";
            try
            {
                items.Add(component is null
                    ? new HeapChild(name, Unreadable, "?", null, null)
                    : SlotChild(runtime, name, component, component.ElementType, component.IsObjectReference,
                        type.GetArrayElementAddress(array.Address, i)));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                items.Add(new HeapChild(name, Unreadable, component?.Name ?? "?", null, null));
            }
        }
        int end = offset + items.Count;
        bool more = end < length;
        return new Page<HeapChild>(items, length, more, more ? end : null);
    }

    // The value stored at one slot (a field or an array element): a reference to an object, a
    // primitive, or a struct, which expands into its own fields.
    static HeapChild SlotChild(ClrRuntime runtime, string name, ClrType? type, ClrElementType elementType, bool isReference, ulong slot)
    {
        var reader = runtime.DataTarget.DataReader;
        if (isReference)
        {
            ulong target = reader.ReadPointer(slot);
            return ObjectChild(name, target == 0 ? default : runtime.Heap.GetObject(target), DeclaredName(type));
        }

        string typeName = type?.Name ?? elementType.ToString();
        if (type?.IsEnum == true)
            elementType = type.GetFieldByName("value__")?.ElementType ?? elementType;
        if (Primitive(reader, elementType, slot) is { } primitive)
            return new HeapChild(name, primitive, typeName, null, null);
        if (type is null)
            return new HeapChild(name, Unreadable, typeName, null, null);
        if (WellKnownStruct(reader, type.Name, slot) is { } known)
            return new HeapChild(name, known, typeName, null, null);
        return new HeapChild(name, $"{{{typeName}}}", typeName, null,
            type.Fields.Length > 0 ? new HeapReference(HeapReferenceKind.Struct, slot, type.MethodTable) : null);
    }

    // A slot's declared type, when the runtime has loaded it. ClrMD stands in for a type the runtime
    // has not loaded yet with a placeholder named after the element kind ("Object"), which would
    // read as a field declared as object: say nothing instead.
    static string? DeclaredName(ClrType? type) => type is { MethodTable: not 0 } ? type.Name : null;

    static HeapChild ObjectChild(string name, ClrObject obj, string? declaredType)
    {
        if (obj.IsNull) return new HeapChild(name, "null", declaredType ?? "?", null, null);
        string address = $"0x{obj.Address:x}";
        var type = obj.Type;
        if (type is null) return new HeapChild(name, Unreadable, declaredType ?? "?", address, null);
        string typeName = type.Name ?? declaredType ?? "?";
        if (type.IsString)
            return new HeapChild(name, Quote(obj.AsString(MaxStringLength + 1) ?? ""), typeName, address, null);
        if (obj.IsArray)
        {
            var arr = obj.AsArray();
            bool expandable = arr.Rank == 1 && arr.Length > 0;
            return new HeapChild(name, $"{{{ArrayValue(type, arr)}}}", typeName, address,
                expandable ? new HeapReference(HeapReferenceKind.Object, obj.Address) : null);
        }
        return new HeapChild(name, $"{{{typeName}}}", typeName, address,
            type.Fields.Length > 0 ? new HeapReference(HeapReferenceKind.Object, obj.Address) : null);
    }

    // T[n] for a vector; the element type and the lengths of each dimension otherwise.
    static string ArrayValue(ClrType type, ClrArray arr)
    {
        string element = type.ComponentType?.Name ?? "?";
        if (arr.Rank == 1) return $"{element}[{arr.Length}]";
        var dims = Enumerable.Range(0, arr.Rank).Select(d => arr.GetLength(d).ToString(CultureInfo.InvariantCulture));
        return $"{element}[{string.Join(",", dims)}]";
    }

    /// <summary>A string as a quoted, escaped literal; one longer than <see cref="MaxStringLength"/>
    /// is cut, and the value says so.</summary>
    internal static string Quote(string s)
    {
        bool cut = s.Length > MaxStringLength;
        var sb = new StringBuilder("\"");
        foreach (char c in cut ? s.AsSpan(0, MaxStringLength) : s.AsSpan())
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsControl(c)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        if (cut) sb.Append(CultureInfo.InvariantCulture, $"... (first {MaxStringLength} characters)");
        return sb.ToString();
    }

    static string? Primitive(IDataReader r, ClrElementType t, ulong at) => t switch
    {
        ClrElementType.Boolean => r.Read<byte>(at) != 0 ? "true" : "false",
        ClrElementType.Char => CharLiteral((char)r.Read<ushort>(at)),
        ClrElementType.Int8 => r.Read<sbyte>(at).ToString(CultureInfo.InvariantCulture),
        ClrElementType.UInt8 => r.Read<byte>(at).ToString(CultureInfo.InvariantCulture),
        ClrElementType.Int16 => r.Read<short>(at).ToString(CultureInfo.InvariantCulture),
        ClrElementType.UInt16 => r.Read<ushort>(at).ToString(CultureInfo.InvariantCulture),
        ClrElementType.Int32 => r.Read<int>(at).ToString(CultureInfo.InvariantCulture),
        ClrElementType.UInt32 => r.Read<uint>(at).ToString(CultureInfo.InvariantCulture),
        ClrElementType.Int64 => r.Read<long>(at).ToString(CultureInfo.InvariantCulture),
        ClrElementType.UInt64 => r.Read<ulong>(at).ToString(CultureInfo.InvariantCulture),
        ClrElementType.Float => r.Read<float>(at).ToString("R", CultureInfo.InvariantCulture),
        ClrElementType.Double => r.Read<double>(at).ToString("R", CultureInfo.InvariantCulture),
        ClrElementType.NativeInt or ClrElementType.NativeUInt or ClrElementType.Pointer or ClrElementType.FunctionPointer
            => $"0x{r.ReadPointer(at):x}",
        _ => null,
    };

    static string CharLiteral(char c) => c switch
    {
        '\'' => "'\\''",
        '\\' => "'\\\\'",
        _ when char.IsControl(c) || char.IsSurrogate(c) => $"'\\u{(int)c:x4}'",
        _ => $"'{c}'",
    };

    // A few structs whose fields say nothing readable on their own, formatted as their value.
    static string? WellKnownStruct(IDataReader r, string? typeName, ulong at) => typeName switch
    {
        "System.Decimal" => r.Read<decimal>(at).ToString(CultureInfo.InvariantCulture),
        // DateTime keeps its kind in the top two bits of its ticks.
        "System.DateTime" => FormatDateTime(r.Read<ulong>(at)),
        "System.TimeSpan" => TimeSpan.FromTicks(r.Read<long>(at)).ToString("c", CultureInfo.InvariantCulture),
        "System.Guid" => r.Read<Guid>(at).ToString("D", CultureInfo.InvariantCulture),
        _ => null,
    };

    static string FormatDateTime(ulong data)
    {
        long ticks = (long)(data & 0x3FFFFFFFFFFFFFFF);
        if (ticks > DateTime.MaxValue.Ticks) return Unreadable;
        var kind = (data >> 62) switch { 1 => DateTimeKind.Utc, 0 => DateTimeKind.Unspecified, _ => DateTimeKind.Local };
        return new DateTime(ticks, kind).ToString("o", CultureInfo.InvariantCulture);
    }
}
