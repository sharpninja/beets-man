using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Defines the Windows Core Audio declarations used by the application render adapter.</summary>
/// <remarks>2026-12-27: Open a shared client on the actual default render endpoint for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
[SupportedOSPlatform("windows")]
internal static class WindowsCoreAudio
{
    internal const int Shared = 0;
    internal const int Media = 11;
    internal const int RawOption = 1;
    internal const int EventCallback = 0x00040000;
    internal const int DefaultSrcQuality = 0x08000000;
    internal const int AutoConvertPcm = unchecked((int)0x80000000);
    internal const int ClsCtxAll = 23;
    internal const int Silent = 2;
    private const int Render = 0;
    private const int Multimedia = 1;
    private const int ActiveDevice = 1;
    private const ushort VariantBoolType = 11;
    private const short VariantTrue = -1;
    private static readonly Guid EnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    /// <summary>Resolves the current default endpoint for the lifetime of the supplied operation.</summary>
    internal static T WithDefault<T>(Func<IMMDevice, string, T> operation) => WithEnumerator(enumerator =>
    {
        Check(enumerator.GetDefaultAudioEndpoint(Render, Multimedia, out var device));
        try
        {
            Check(device.GetId(out var id));
            return operation(device, id);
        }
        finally { Release(device); }
    });

    /// <summary>Activates the captured endpoint by its Core Audio identity on the worker thread.</summary>
    /// <remarks>2026-12-28: Keep the audio client bound to the selected endpoint for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    internal static void WithEndpoint(string endpoint, Action<IMMDevice> operation) => WithEnumerator(enumerator =>
    {
        Check(enumerator.GetDevice(endpoint, out var device));
        try { operation(device); }
        finally { Release(device); }
        return true;
    });

    /// <summary>Reads PKEY_Devices_AudioDevice_RawProcessingSupported without activating an audio client.</summary>
    /// <remarks>2027-01-01: Prevent capability discovery from opening a RAW stream for TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
    /// <param name="endpoint">The selected render endpoint's Core Audio identifier.</param>
    /// <returns>Whether the endpoint declares RAW support.</returns>
    internal static bool ReadDeclaredRawSupport(string endpoint)
    {
        var supported = false;
        WithEndpoint(endpoint, device =>
        {
            if (device.OpenPropertyStore(0, out var properties) < 0)
                return;
            try
            {
                var key = new PropertyKey { FormatId = new("8943B373-388C-4395-B557-BC6DBAFFAFDB"), PropertyId = 2 };
                if (properties.GetValue(ref key, out var value) < 0)
                    return;
                try { supported = value.Type == VariantBoolType && value.Boolean == VariantTrue; }
                finally { PropVariantClear(ref value); }
            }
            finally { Release(properties); }
        });
        return supported;
    }

    /// <summary>Returns active render identities without changing the system audio selection.</summary>
    /// <remarks>2026-12-28: Supply a distinct live endpoint to the native TEST-PLAYBACKPROFILE-001#ac-mock-then-bind witness.</remarks>
    internal static IReadOnlyList<string> ReadActiveRenderEndpoints() => WithEnumerator(enumerator =>
    {
        Check(enumerator.EnumAudioEndpoints(Render, ActiveDevice, out var collection));
        try
        {
            Check(collection.GetCount(out var count));
            var endpoints = new List<string>(checked((int)count));
            for (var index = 0u; index < count; index++)
            {
                Check(collection.Item(index, out var device));
                try
                {
                    Check(device.GetId(out var endpoint));
                    endpoints.Add(endpoint);
                }
                finally { Release(device); }
            }
            return endpoints;
        }
        finally { Release(collection); }
    });

    /// <summary>Owns COM enumerator access for one synchronous endpoint query.</summary>
    /// <remarks>2026-12-28: Reuse the native enumerator lifecycle for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    private static T WithEnumerator<T>(Func<IMMDeviceEnumerator, T> operation)
    {
        var type = Type.GetTypeFromCLSID(EnumeratorClass, throwOnError: true)!;
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
        try { return operation(enumerator); }
        finally { Release(enumerator); }
    }

    /// <summary>Reads the display name separately from the stable endpoint identity.</summary>
    internal static string ReadFriendlyName(IMMDevice device)
    {
        const string fallback = "Windows default playback device";
        if (device.OpenPropertyStore(0, out var properties) < 0)
            return fallback;
        try
        {
            var name = new PropertyKey { FormatId = new("A45C254E-DF1C-4EFD-8020-67D146A850E0"), PropertyId = 14 };
            if (properties.GetValue(ref name, out var value) < 0)
                return fallback;
            try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Value) ?? fallback : fallback; }
            finally { PropVariantClear(ref value); }
        }
        finally { Release(properties); }
    }

    /// <summary>Throws for a native HRESULT failure and preserves its error code.</summary>
    internal static void Check(int result)
    {
        if (result < 0)
            throw new COMException("Windows Core Audio call failed.", result);
    }

    /// <summary>Releases an acquired Core Audio interface.</summary>
    internal static void Release(object? value)
    {
        if (value is not null)
            Marshal.ReleaseComObject(value);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropVariant variant);

    /// <summary>Defines WAVEFORMATEX for interleaved float samples from the mixer.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormat
    {
        internal short Tag;
        internal short Channels;
        internal int SampleRate;
        internal int AverageBytesPerSecond;
        internal short BlockAlign;
        internal short BitsPerSample;
        internal short ExtraSize;

        /// <summary>Creates a float PCM format with the mixer sample rate and channel count.</summary>
        internal static WaveFormat Float(int rate, short channels) => new()
        {
            Tag = 3,
            Channels = channels,
            SampleRate = rate,
            AverageBytesPerSecond = rate * channels * sizeof(float),
            BlockAlign = (short)(channels * sizeof(float)),
            BitsPerSample = 32
        };
    }

    /// <summary>Defines AUDIOCLIENT_PROPERTIES for a shared Media render client.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ClientProperties
    {
        internal int Size;
        internal int Offload;
        internal int Category;
        internal int Options;
    }

    /// <summary>Identifies a property in the Windows endpoint property store.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey
    {
        internal Guid FormatId;
        internal int PropertyId;
    }

    /// <summary>Defines the property value exchanged with the x64 Windows property store.</summary>
    /// <remarks>2027-01-01: Read the 16-bit VARIANT_BOOL without activating a client for TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PropVariant
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal IntPtr Value;
        [FieldOffset(8)] internal short Boolean;
    }

    /// <summary>Declares IMMDeviceEnumerator through the last slot the adapter uses.</summary>
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int state, out IMMDeviceCollection endpoints);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice endpoint);
    }

    /// <summary>Declares the active endpoint collection returned by Core Audio.</summary>
    /// <remarks>2026-12-28: Read render endpoint identities under TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-28: Match the IMMDeviceCollection IID declared in the Windows SDK mmdeviceapi.h for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice endpoint);
    }

    /// <summary>Declares IMMDevice activation, property store opening, and endpoint identification.</summary>
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr activation, [MarshalAs(UnmanagedType.IUnknown)] out object client);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    /// <summary>Declares IPropertyStore through the first value retrieval slot.</summary>
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    /// <summary>Declares IAudioClient2 in native vtable order through SetClientProperties.</summary>
    [ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient2
    {
        [PreserveSig] int Initialize(int shareMode, int flags, long duration, long period, ref WaveFormat format, IntPtr session);
        [PreserveSig] int GetBufferSize(out int frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out int frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr alternative);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        [PreserveSig] int IsOffloadCapable(int category, [MarshalAs(UnmanagedType.Bool)] out bool supported);
        [PreserveSig] int SetClientProperties(ref ClientProperties properties);
    }

    /// <summary>Declares the matched acquire and release calls for the WASAPI render buffer.</summary>
    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(int frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(int frames, int flags);
    }
}
