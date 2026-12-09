using System.Runtime.InteropServices;
using Microsoft.Windows.Widgets.Providers;
using WinRT;

namespace Win11StockWidget.Com;

internal static class Guids
{
    public const string IClassFactory = "00000001-0000-0000-C000-000000000046";
    public const string IUnknown = "00000000-0000-0000-C000-000000000046";
}

[ComImport]
[ComVisible(false)]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid(Guids.IClassFactory)]
internal interface IClassFactory
{
    [PreserveSig]
    int CreateInstance(nint pUnkOuter, ref Guid riid, out nint ppvObject);

    [PreserveSig]
    int LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock);
}

[ComVisible(true)]
internal sealed class WidgetProviderFactory<T> : IClassFactory where T : IWidgetProvider, new()
{
    private const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);
    private const int E_NOINTERFACE = unchecked((int)0x80004002);

    public int CreateInstance(nint pUnkOuter, ref Guid riid, out nint ppvObject)
    {
        ppvObject = nint.Zero;
        if (pUnkOuter != nint.Zero)
        {
            return CLASS_E_NOAGGREGATION;
        }

        nint provider = nint.Zero;
        try
        {
            provider = MarshalInspectable<IWidgetProvider>.FromManaged(new T());
            if (riid == Guid.Parse(Guids.IUnknown) || riid == typeof(IWidgetProvider).GUID)
            {
                ppvObject = provider;
                provider = nint.Zero;
                return 0;
            }

            int hr = Marshal.QueryInterface(provider, ref riid, out nint queried);
            if (hr < 0)
            {
                return E_NOINTERFACE;
            }

            ppvObject = queried;
            return 0;
        }
        finally
        {
            if (provider != nint.Zero)
            {
                Marshal.Release(provider);
            }
        }
    }

    public int LockServer(bool fLock) => 0;
}

internal static class ComServer
{
    private const uint CLSCTX_LOCAL_SERVER = 0x4;
    private const uint REGCLS_MULTIPLEUSE = 1;

    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rclsid,
        [MarshalAs(UnmanagedType.IUnknown)] object pUnk,
        uint dwClsContext,
        uint flags,
        out uint lpdwRegister);

    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint dwRegister);

    public static uint RegisterClassObject(Guid clsid, object factory)
    {
        int hr = CoRegisterClassObject(clsid, factory, CLSCTX_LOCAL_SERVER, REGCLS_MULTIPLEUSE, out uint cookie);
        Marshal.ThrowExceptionForHR(hr);
        return cookie;
    }

    public static void RevokeClassObject(uint cookie)
    {
        if (cookie != 0)
        {
            _ = CoRevokeClassObject(cookie);
        }
    }
}
