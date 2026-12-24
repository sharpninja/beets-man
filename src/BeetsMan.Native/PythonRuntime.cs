using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace BeetsMan.Native;

/// <summary>Owns one interpreter and its C API references on the native worker thread.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open, TR-NATIVELIBRARY-ARCH-001#ac-contract and NATIVE-ADAPTER-BEETSMAN use the installed stock Library API without executing external Python tools.</remarks>
internal sealed partial class PythonRuntime : IDisposable
{
    private const string RuntimeLibrary = "beetsman-worker-cpython";
    private static int processOwner;
    private readonly List<nint> owned = [];
    private readonly nint home;
    private bool disposed;

    /// <summary>Loads the explicitly resolved shared runtime for this dedicated worker process.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract isolates interpreter state and limits extension loading to a selected installation.</remarks>
    /// <param name="runtime">The validated shared library, standard library home and selected package roots.</param>
    internal PythonRuntime(NativeRuntimePaths runtime)
    {
        var libraryPath = runtime.Library;
        if (!Path.IsPathFullyQualified(libraryPath) || !File.Exists(libraryPath))
        {
            throw new DllNotFoundException("The installed CPython runtime was not resolved.");
        }
        if (Interlocked.Exchange(ref processOwner, 1) != 0)
        {
            throw new InvalidOperationException("A native worker process admits one interpreter.");
        }

        var handle = OperatingSystem.IsWindows()
            ? NativeLibrary.Load(libraryPath)
            : OperatingSystem.IsLinux() ? OpenLinux(libraryPath, 0x102) : 0; // RTLD_NOW | RTLD_GLOBAL supports stock extension modules.
        if (handle == 0)
        {
            throw new DllNotFoundException("The installed CPython shared library could not be loaded.");
        }
        NativeLibrary.SetDllImportResolver(typeof(PythonRuntime).Assembly,
            (name, _, _) => string.Equals(name, RuntimeLibrary, StringComparison.Ordinal) ? handle : 0);
        Marshal.WriteInt32(NativeLibrary.GetExport(handle, "Py_IsolatedFlag"), 1);
        Marshal.WriteInt32(NativeLibrary.GetExport(handle, "Py_NoSiteFlag"), 1);
        Marshal.WriteInt32(NativeLibrary.GetExport(handle, "Py_DontWriteBytecodeFlag"), 1);
        home = AllocateWideString(runtime.Home);
        SetHome(home);
        Initialize(0);
        try
        {
            var system = Import("sys");
            // Vendor migration notices use Python stdout. The worker owns that channel for typed JSON.
            SetAttr(system, "stdout", Attr(system, "stderr"));
            var searchPaths = Attr(system, "path");
            foreach (var path in runtime.Packages) Method(searchPaths, "append", Str(path));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Imports a named module from the worker's configured installed-runtime search path.</summary>
    internal nint Import(string name) => Own(ImportModule(name));

    /// <summary>Retains a named Python attribute for the current reference scope.</summary>
    internal nint Attr(nint obj, string name) => Own(GetAttribute(obj, name));

    /// <summary>Sets a known Python attribute on an owned object.</summary>
    internal void SetAttr(nint obj, string name, nint value) => CheckStatus(SetAttribute(obj, name, value));

    /// <summary>Stores UTF-8 text without dropping data after an embedded null.</summary>
    internal nint Str(string value) => Own(UnicodeFromString(value, Encoding.UTF8.GetByteCount(value)));

    /// <summary>Creates a Python integer with an exact signed 64-bit value.</summary>
    internal nint Int(long value) => Own(LongFromLongLong(value));

    /// <summary>Creates a Python Boolean keyword value.</summary>
    internal nint Bool(bool value) => Own(BoolFromLong(value ? 1 : 0));

    /// <summary>Creates a Python floating-point metadata value.</summary>
    internal nint Float(double value) => Own(FloatFromDouble(value));

    /// <summary>Copies an exact Python bytes value without decoding it as a file name.</summary>
    internal byte[] ReadBytes(nint obj)
    {
        CheckStatus(BytesAsStringAndSize(obj, out var source, out var size));
        var buffer = new byte[checked((int)size)];
        Marshal.Copy(source, buffer, 0, buffer.Length);
        return buffer;
    }

    /// <summary>Creates exact Python bytes from a wire metadata value.</summary>
    internal unsafe nint WriteBytes(byte[] value)
    {
        fixed (byte* buffer = value)
        {
            return Own(BytesFromStringAndSize((nint)buffer, value.Length));
        }
    }

    /// <summary>Reads a required mapping member.</summary>
    internal nint Get(nint obj, string key)
    {
        var keyObj = Checked(UnicodeFromString(key, Encoding.UTF8.GetByteCount(key)));
        try { return Own(GetItem(obj, keyObj)); }
        finally { Decrement(keyObj); }
    }

    /// <summary>Reads an encoded text value with its exact byte count.</summary>
    internal string Text(nint obj)
    {
        var value = Checked(ObjectString(obj));
        try
        {
            var text = Checked(UnicodeAsUtf8(value, out var size));
            return Marshal.PtrToStringUTF8(text, checked((int)size)) ?? string.Empty;
        }
        finally { Decrement(value); }
    }

    /// <summary>Reads Python integer, floating-point or Boolean values as the corresponding CLR type.</summary>
    internal long Number(nint obj)
    {
        var result = LongAsLongLong(obj);
        if (ErrorOccurred() != 0) throw ClearError();
        return result;
    }

    /// <summary>Reads a beets duration or timestamp numeric field.</summary>
    internal double Decimal(nint obj)
    {
        var result = FloatAsDouble(obj);
        if (ErrorOccurred() != 0) throw ClearError();
        return result;
    }

    /// <summary>Evaluates a stock config or Python value as a Boolean.</summary>
    internal bool Truth(nint obj)
    {
        var result = IsTrue(obj);
        CheckStatus(result);
        return result != 0;
    }

    /// <summary>Calls a named bound method using only typed C API objects.</summary>
    internal nint Method(nint obj, string name, params nint[] args)
    {
        var method = Checked(GetAttribute(obj, name));
        try { return Call(method, args); }
        finally { Decrement(method); }
    }

    /// <summary>Calls a stock callable without evaluating source text or leaking positional arguments.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract uses typed Library constructor and transaction inputs.
    /// 2026-12-13: FR-NATIVELIBRARY-001#ac-native-query optionally reports only the expected stock exception as invalid input.</remarks>
    internal nint Call(nint callable, IReadOnlyList<nint> args, IReadOnlyDictionary<string, nint>? fields = null, nint expectedError = 0)
    {
        var tuple = Checked(NewTuple(args.Count));
        nint keywords = 0;
        try
        {
            for (var index = 0; index < args.Count; index++)
            {
                Increment(args[index]);
                CheckStatus(SetTupleItem(tuple, index, args[index]));
            }
            if (fields is not null)
            {
                keywords = Checked(NewDictionary());
                foreach (var (name, value) in fields)
                {
                    CheckStatus(SetDictionaryString(keywords, name, value));
                }
            }
            var result = CallObject(callable, tuple, keywords);
            if (result == 0 && expectedError != 0 && ExceptionMatches(expectedError) != 0)
            {
                ClearPythonError();
                return 0;
            }
            return Own(result);
        }
        finally
        {
            if (keywords != 0) Decrement(keywords);
            Decrement(tuple);
        }
    }

    /// <summary>Reads stock beets query results without keeping every Python model alive.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open disposes each row after projection.</remarks>
    internal IEnumerable<nint> Rows(nint result)
    {
        var iterator = Checked(GetIterator(result));
        try
        {
            while (true)
            {
                var row = Next(iterator);
                if (row == 0)
                {
                    if (ErrorOccurred() != 0) throw ClearError();
                    yield break;
                }
                var start = owned.Count;
                try { yield return row; }
                finally
                {
                    Release(start);
                    Decrement(row);
                }
            }
        }
        finally { Decrement(iterator); }
    }

    /// <summary>Releases native objects allocated for one model while retaining its managed result.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps transient native references bounded while staging complete catalogs.</remarks>
    internal T Scoped<T>(Func<T> action)
    {
        var start = owned.Count;
        try { return action(); }
        finally { Release(start); }
    }

    /// <summary>Finalizes the owned interpreter after returning allocated references.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract leaves the loaded runtime handle to the short-lived worker process.</remarks>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Release(0);
        _ = FinalizeInterpreter();
        Marshal.FreeCoTaskMem(home);
    }

    /// <summary>Allocates an installed runtime path using the native platform's wchar_t width.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract pins the standard library instead of executing startup paths from the environment.</remarks>
    private static nint AllocateWideString(string value)
    {
        if (OperatingSystem.IsWindows()) return Marshal.StringToCoTaskMemUni(value);
        var bytes = Encoding.UTF32.GetBytes(value + '\0');
        var pointer = Marshal.AllocCoTaskMem(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return pointer;
    }

    private void Release(int start)
    {
        for (var index = owned.Count - 1; index >= start; index--) Decrement(owned[index]);
        owned.RemoveRange(start, owned.Count - start);
    }

    private nint Own(nint obj)
    {
        owned.Add(Checked(obj));
        return obj;
    }

    private static nint Checked(nint value) => value == 0 ? throw ClearError() : value;

    private static void CheckStatus(int status)
    {
        if (status < 0) throw ClearError();
    }

    private static InvalidOperationException ClearError()
    {
        // Arbitrary configuration or library contents can appear in exception messages.
        ClearPythonError();
        return new InvalidOperationException("The installed Python library API failed.");
    }

    [LibraryImport("libdl.so.2", EntryPoint = "dlopen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint OpenLinux(string name, int flags);
    [LibraryImport(RuntimeLibrary, EntryPoint = "Py_InitializeEx")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void Initialize(int installSignalHandlers);
    [LibraryImport(RuntimeLibrary, EntryPoint = "Py_SetPythonHome")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void SetHome(nint home);
    [LibraryImport(RuntimeLibrary, EntryPoint = "Py_FinalizeEx")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int FinalizeInterpreter();
    [LibraryImport(RuntimeLibrary, EntryPoint = "Py_IncRef")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void Increment(nint obj);
    [LibraryImport(RuntimeLibrary, EntryPoint = "Py_DecRef")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void Decrement(nint obj);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyErr_Clear")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void ClearPythonError();
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyErr_Occurred")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint ErrorOccurred();
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyImport_ImportModule", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint ImportModule(string name);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyObject_GetAttrString", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint GetAttribute(nint obj, string name);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyObject_SetAttrString", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int SetAttribute(nint obj, string name, nint value);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyObject_GetItem")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint GetItem(nint obj, nint key);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyObject_GetIter")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint GetIterator(nint obj);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyIter_Next")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint Next(nint obj);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyObject_Str")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint ObjectString(nint obj);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyUnicode_AsUTF8AndSize")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint UnicodeAsUtf8(nint obj, out nint size);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyUnicode_FromStringAndSize", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint UnicodeFromString(string value, nint size);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyLong_FromLongLong")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint LongFromLongLong(long value);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyLong_AsLongLong")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial long LongAsLongLong(nint value);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyFloat_AsDouble")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial double FloatAsDouble(nint value);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyFloat_FromDouble")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint FloatFromDouble(double value);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyBytes_AsStringAndSize")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int BytesAsStringAndSize(nint value, out nint buffer, out nint size);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyBytes_FromStringAndSize")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint BytesFromStringAndSize(nint value, nint size);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyBool_FromLong")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint BoolFromLong(int value);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyObject_IsTrue")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int IsTrue(nint value);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyTuple_New")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint NewTuple(nint size);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyTuple_SetItem")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int SetTupleItem(nint tuple, nint index, nint value);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyDict_New")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint NewDictionary();
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyDict_SetItemString", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int SetDictionaryString(nint dictionary, string key, nint value);
    [LibraryImport(RuntimeLibrary, EntryPoint = "PyObject_Call")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint CallObject(nint callable, nint args, nint kwargs);
}
