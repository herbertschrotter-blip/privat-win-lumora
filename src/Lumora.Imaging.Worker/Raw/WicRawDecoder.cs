using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using OpenCvSharp;

namespace Lumora.Imaging.Worker.Raw;

/// <summary>
/// Rückfall für Rohformate ohne eigene Entwicklung (andere Hersteller, DNG-Varianten wie verlustfrei JPEG; ADR-0078 Stufe 3): die
/// Raw-Bilderweiterung aus dem Microsoft Store („Microsoft Raw Image Decoder“) gezielt über ihre CLSID — WPF nähme bei DNG sonst den
/// eingebauten DNG-Decoder, der nur die eingebettete Vorschau 960 × 640 liefert (Spike 20). Nur 8 bit (die Erweiterung liefert nativ
/// nicht mehr), BGR, Ausrichtung wendet der Aufrufer an. Port aus Spike 20.
/// </summary>
internal static class WicRawDecoder
{
    /// <summary>CLSID des „Microsoft Raw Image Decoder“.</summary>
    public static readonly Guid RawDecoderClsid = new("41945702-8302-44a6-9445-ac98e8afa086");

    private static readonly Guid FactoryClsid = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid Bgr24 = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");
    private static readonly Lazy<(bool Available, string Version)> Probe = new(ProbeCodec, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Raw-Bilderweiterung vorhanden?</summary>
    public static bool IsAvailable => Probe.Value.Available;

    public static string Version => Probe.Value.Version;

    /// <summary>Dekodiert in voller Größe (8 bit BGR).</summary>
    public static Mat Decode(string path)
    {
        var factory = Factory();
        var info = FindDecoder(factory) ?? throw new NotSupportedException("Raw-Bilderweiterung fehlt.");
        IWICBitmapDecoder? decoder = null;
        IStream? stream = null;
        IWICBitmapSource? frame = null;
        IWICFormatConverter? converter = null;
        try
        {
            Marshal.ThrowExceptionForHR(info.CreateInstance(out decoder));
            Marshal.ThrowExceptionForHR(SHCreateStreamOnFileEx(path, 0x20 /* STGM_SHARE_DENY_WRITE */, 0, false, IntPtr.Zero, out stream));
            Marshal.ThrowExceptionForHR(decoder.Initialize(stream, 1 /* WICDecodeMetadataCacheOnLoad */));
            Marshal.ThrowExceptionForHR(decoder.GetFrame(0, out frame));
            Marshal.ThrowExceptionForHR(frame.GetSize(out var w, out var h));
            Marshal.ThrowExceptionForHR(factory.CreateFormatConverter(out converter));
            var target = Bgr24;
            Marshal.ThrowExceptionForHR(converter.Initialize(frame, ref target, 0, IntPtr.Zero, 0, 0));
            var mat = new Mat(h, w, MatType.CV_8UC3);
            try
            {
                var stride = (int)mat.Step();
                Marshal.ThrowExceptionForHR(converter.CopyPixels(IntPtr.Zero, stride, stride * h, mat.Data));
                return mat;
            }
            catch
            {
                mat.Dispose();
                throw;
            }
        }
        finally
        {
            Release(converter);
            Release(frame);
            Release(decoder);
            Release(stream);
            Release(info);
            Release(factory);
        }
    }

    private static (bool, string) ProbeCodec()
    {
        try
        {
            var factory = Factory();
            var info = FindDecoder(factory);
            if (info is null)
            {
                return (false, string.Empty);
            }

            var sb = new StringBuilder(256);
            info.GetVersion(sb.Capacity, sb, out _);
            Release(info);
            Release(factory);
            return (true, sb.ToString());
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            return (false, string.Empty);
        }
    }

    private static IWICImagingFactory Factory()
        => (IWICImagingFactory)Activator.CreateInstance(Type.GetTypeFromCLSID(FactoryClsid, throwOnError: true)!)!;

    private static IWICBitmapDecoderInfo? FindDecoder(IWICImagingFactory factory)
    {
        // Decoder (1); auch nicht signierte (0x40000000) — die Store-Erweiterung meldet sich so
        Marshal.ThrowExceptionForHR(factory.CreateComponentEnumerator(1, 0x40000000, out var enumerator));
        try
        {
            while (enumerator.Next(1, out var item, out var fetched) == 0 && fetched == 1)
            {
                if (item is IWICBitmapDecoderInfo info && info.GetCLSID(out var clsid) == 0 && clsid == RawDecoderClsid)
                {
                    return info;
                }

                Release(item);
            }
        }
        finally
        {
            Release(enumerator);
        }

        return null;
    }

    private static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
        {
            Marshal.ReleaseComObject(com);
        }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateStreamOnFileEx(string file, int mode, int attributes, [MarshalAs(UnmanagedType.Bool)] bool create, IntPtr template, out IStream stream);

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        [PreserveSig] int CreateDecoderFromFilename(IntPtr a, IntPtr b, int c, int d, out IntPtr e);
        [PreserveSig] int CreateDecoderFromStream(IntPtr a, IntPtr b, int c, out IntPtr d);
        [PreserveSig] int CreateDecoderFromFileHandle(IntPtr a, IntPtr b, int c, out IntPtr d);
        [PreserveSig] int CreateComponentInfo(ref Guid clsid, out IntPtr info);
        [PreserveSig] int CreateDecoder(ref Guid format, IntPtr vendor, out IntPtr decoder);
        [PreserveSig] int CreateEncoder(IntPtr a, IntPtr b, out IntPtr c);
        [PreserveSig] int CreatePalette(out IntPtr p);
        [PreserveSig] int CreateFormatConverter([MarshalAs(UnmanagedType.Interface)] out IWICFormatConverter converter);
        [PreserveSig] int CreateBitmapScaler(out IntPtr s);
        [PreserveSig] int CreateBitmapClipper(out IntPtr s);
        [PreserveSig] int CreateBitmapFlipRotator(out IntPtr s);
        [PreserveSig] int CreateStream(out IntPtr s);
        [PreserveSig] int CreateColorContext(out IntPtr s);
        [PreserveSig] int CreateColorTransformer(out IntPtr s);
        [PreserveSig] int CreateBitmap(int a, int b, IntPtr c, int d, out IntPtr e);
        [PreserveSig] int CreateBitmapFromSource(IntPtr a, int b, out IntPtr c);
        [PreserveSig] int CreateBitmapFromSourceRect(IntPtr a, int b, int c, int d, int e, out IntPtr f);
        [PreserveSig] int CreateBitmapFromMemory(int a, int b, IntPtr c, int d, int e, IntPtr f, out IntPtr g);
        [PreserveSig] int CreateBitmapFromHBITMAP(IntPtr a, IntPtr b, int c, out IntPtr d);
        [PreserveSig] int CreateBitmapFromHICON(IntPtr a, out IntPtr b);
        [PreserveSig] int CreateComponentEnumerator(int types, int options, [MarshalAs(UnmanagedType.Interface)] out IEnumUnknown enumerator);
    }

    [ComImport, Guid("00000100-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumUnknown
    {
        [PreserveSig] int Next(int count, [MarshalAs(UnmanagedType.IUnknown)] out object item, out int fetched);
        [PreserveSig] int Skip(int count);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumUnknown e);
    }

    [ComImport, Guid("d8cd007f-d08f-4191-9bfc-236ea7f0e4b5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoderInfo
    {
        [PreserveSig] int GetComponentType(out int type);
        [PreserveSig] int GetCLSID(out Guid clsid);
        [PreserveSig] int GetSigningStatus(out int status);
        [PreserveSig] int GetAuthor(int count, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder sb, out int actual);
        [PreserveSig] int GetVendorGUID(out Guid vendor);
        [PreserveSig] int GetVersion(int count, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder sb, out int actual);
        [PreserveSig] int GetSpecVersion(int count, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder sb, out int actual);
        [PreserveSig] int GetFriendlyName(int count, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder sb, out int actual);
        [PreserveSig] int GetContainerFormat(out Guid format);
        [PreserveSig] int GetPixelFormats(int count, IntPtr formats, out int actual);
        [PreserveSig] int GetColorManagementVersion(int count, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder sb, out int actual);
        [PreserveSig] int GetDeviceManufacturer(int count, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder sb, out int actual);
        [PreserveSig] int GetDeviceModels(int count, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder sb, out int actual);
        [PreserveSig] int GetMimeTypes(int count, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder sb, out int actual);
        [PreserveSig] int GetFileExtensions(int count, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder sb, out int actual);
        [PreserveSig] int DoesSupportAnimation(out bool value);
        [PreserveSig] int DoesSupportChromakey(out bool value);
        [PreserveSig] int DoesSupportLossless(out bool value);
        [PreserveSig] int DoesSupportMultiframe(out bool value);
        [PreserveSig] int MatchesMimeType([MarshalAs(UnmanagedType.LPWStr)] string mime, out bool value);
        [PreserveSig] int GetPatterns(int size, IntPtr patterns, out int count, out int actual);
        [PreserveSig] int MatchesPattern(IStream stream, out bool value);
        [PreserveSig] int CreateInstance([MarshalAs(UnmanagedType.Interface)] out IWICBitmapDecoder decoder);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        [PreserveSig] int QueryCapability(IStream stream, out int capability);
        [PreserveSig] int Initialize(IStream stream, int options);
        [PreserveSig] int GetContainerFormat(out Guid format);
        [PreserveSig] int GetDecoderInfo(out IntPtr info);
        [PreserveSig] int CopyPalette(IntPtr palette);
        [PreserveSig] int GetMetadataQueryReader(out IntPtr reader);
        [PreserveSig] int GetPreview(out IntPtr preview);
        [PreserveSig] int GetColorContexts(int count, IntPtr contexts, out int actual);
        [PreserveSig] int GetThumbnail(out IntPtr thumbnail);
        [PreserveSig] int GetFrameCount(out int count);
        [PreserveSig] int GetFrame(int index, [MarshalAs(UnmanagedType.Interface)] out IWICBitmapSource frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        [PreserveSig] int GetSize(out int width, out int height);
        [PreserveSig] int GetPixelFormat(out Guid format);
        [PreserveSig] int GetResolution(out double x, out double y);
        [PreserveSig] int CopyPalette(IntPtr palette);
        [PreserveSig] int CopyPixels(IntPtr rect, int stride, int size, IntPtr buffer);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICFormatConverter
    {
        [PreserveSig] int GetSize(out int width, out int height);
        [PreserveSig] int GetPixelFormat(out Guid format);
        [PreserveSig] int GetResolution(out double x, out double y);
        [PreserveSig] int CopyPalette(IntPtr palette);
        [PreserveSig] int CopyPixels(IntPtr rect, int stride, int size, IntPtr buffer);
        [PreserveSig] int Initialize(IWICBitmapSource source, ref Guid target, int dither, IntPtr palette, double alpha, int paletteType);
        [PreserveSig] int CanConvert(ref Guid source, ref Guid target, out bool value);
    }
}
