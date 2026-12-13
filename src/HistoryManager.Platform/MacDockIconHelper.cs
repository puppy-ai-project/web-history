using System.Runtime.InteropServices;

namespace HistoryManager.Platform;

/// <summary>
/// Sets the macOS Dock icon at runtime via AppKit (NSApplication.sharedApplication.setApplicationIconImage:)
/// so both bundled .app launches and direct dotnet runs display the custom HistoryManager icon in the Dock.
/// </summary>
public static class MacDockIconHelper
{
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjCLib, EntryPoint = "objc_getClass")]
    private static extern IntPtr ObjcGetClass(string name);

    [DllImport(ObjCLib, EntryPoint = "sel_registerName")]
    private static extern IntPtr SelRegisterName(string name);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcMsgSend(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcMsgSend_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcMsgSend_BytesLen(IntPtr receiver, IntPtr selector, IntPtr bytes, nuint length);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void ObjcMsgSend_Void_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool ObjcMsgSend_Bool_Int64(IntPtr receiver, IntPtr selector, long arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void ObjcMsgSend_Void_Bool(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.I1)] bool arg1);

    /// <summary>
    /// Switches macOS NSApplication activation policy:
    /// - showInDock = true  -> Regular (0): shows in Dock and activates app.
    /// - showInDock = false -> Accessory (1): removes Dock running dot while keeping silent background sync alive.
    /// </summary>
    public static bool TrySetDockVisibility(bool showInDock)
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            var nsAppClass = ObjcGetClass("NSApplication");
            if (nsAppClass == IntPtr.Zero) return false;
            var sharedApp = ObjcMsgSend(nsAppClass, SelRegisterName("sharedApplication"));
            if (sharedApp == IntPtr.Zero) return false;

            var ok = ObjcMsgSend_Bool_Int64(sharedApp, SelRegisterName("setActivationPolicy:"), showInDock ? 0 : 1);
            if (showInDock)
            {
                ObjcMsgSend_Void_Bool(sharedApp, SelRegisterName("activateIgnoringOtherApps:"), true);
            }
            return ok;
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySetDockIcon(byte[] pngBytes)
    {
        if (!OperatingSystem.IsMacOS() || pngBytes is null || pngBytes.Length == 0)
            return false;

        try
        {
            var nsAppClass = ObjcGetClass("NSApplication");
            var nsDataClass = ObjcGetClass("NSData");
            var nsImageClass = ObjcGetClass("NSImage");
            if (nsAppClass == IntPtr.Zero || nsDataClass == IntPtr.Zero || nsImageClass == IntPtr.Zero)
                return false;

            var sharedApp = ObjcMsgSend(nsAppClass, SelRegisterName("sharedApplication"));
            if (sharedApp == IntPtr.Zero)
                return false;

            var handle = GCHandle.Alloc(pngBytes, GCHandleType.Pinned);
            try
            {
                var nsData = ObjcMsgSend_BytesLen(
                    nsDataClass,
                    SelRegisterName("dataWithBytes:length:"),
                    handle.AddrOfPinnedObject(),
                    (nuint)pngBytes.Length);
                if (nsData == IntPtr.Zero)
                    return false;

                var nsImageAlloc = ObjcMsgSend(nsImageClass, SelRegisterName("alloc"));
                var nsImage = ObjcMsgSend_IntPtr(nsImageAlloc, SelRegisterName("initWithData:"), nsData);
                if (nsImage == IntPtr.Zero)
                    return false;

                ObjcMsgSend_Void_IntPtr(sharedApp, SelRegisterName("setApplicationIconImage:"), nsImage);

                var dockTile = ObjcMsgSend(sharedApp, SelRegisterName("dockTile"));
                if (dockTile != IntPtr.Zero)
                {
                    ObjcMsgSend(dockTile, SelRegisterName("display"));
                }

                ObjcMsgSend(nsImage, SelRegisterName("release"));
                return true;
            }
            finally
            {
                handle.Free();
            }
        }
        catch
        {
            // Best-effort: never fail app startup if AppKit isn't initialized (e.g. headless tests)
            return false;
        }
    }
}
