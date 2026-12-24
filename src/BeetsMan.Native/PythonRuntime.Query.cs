using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BeetsMan.Native;

internal sealed partial class PythonRuntime
{
    /// <summary>Creates a stock API sequence while retaining the exact managed argument boundaries.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query preserves individual search tokens, including spaces and native sort terms.</remarks>
    internal nint Tuple(IReadOnlyList<nint> values)
    {
        var tuple = Own(NewTuple(values.Count));
        for (var index = 0; index < values.Count; index++)
        {
            Increment(values[index]);
            CheckStatus(SetTupleItem(tuple, index, values[index]));
        }
        return tuple;
    }

    /// <summary>Distinguishes the requested stock input error from unrelated runtime or library failures.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-inspection keep invalid terms separate from unavailable configured runtime diagnostics.</remarks>
    internal bool TryMethod(nint obj, string name, nint expectedError, out nint result, params nint[] args)
    {
        var method = Checked(GetAttribute(obj, name));
        try
        {
            result = Call(method, args, expectedError: expectedError);
            return result != 0;
        }
        finally { Decrement(method); }
    }

    [LibraryImport(RuntimeLibrary, EntryPoint = "PyErr_ExceptionMatches")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int ExceptionMatches(nint exception);
}
